# Triển khai miễn phí: VM e2-micro + runner trên Cloud Run + Neon (tự deploy khi merge)

Hệ thống chia làm hai phần, mỗi phần nằm gọn trong gói miễn phí của Google Cloud:

- **VM e2-micro** (1 GB RAM) chạy liên tục: API, worker và Caddy (HTTPS tự động). Image nhẹ, không có Portal, trình duyệt hay Node.
- **Portal web** nằm trên **Vercel**, tự deploy khi merge vào `pr-quality-web` và chuyển tiếp `/v1` sang API (xem mục "Web trên Vercel").
- **Cloud Run `prq-runner`** chỉ chạy khi có việc: build, test, Playwright, Runbox. Không có việc thì tắt về 0 và không tốn tiền.

Database là **Neon** (4 project Free). GitHub Actions build cả hai image; VM không phải build gì.

```text
merge PR vào main (pr-quality-api)  ─┬─▶ GitHub Actions "deploy": test → build 2 image
chạy tay (Run workflow)             ─┘     │ Workload Identity (không lưu khóa Google)   │ SSH (khóa riêng, host key cố định)
                                           ▼                                             ▼
                              Artifact Registry → Cloud Run prq-runner        VM: nạp image → thay container → healthy? nếu không: rollback

Trình duyệt ─HTTPS─▶ Vercel (Portal; /v1 chuyển tiếp) ─▶ Caddy ─▶ API (VM) ─TLS─▶ Neon (dữ liệu, hàng đợi job, khóa mã hóa)
                               └─ ID token của VM ─▶ prq-runner (Cloud Run): workspace, lệnh, app thử, Playwright
```

## Chi phí ước tính (bản demo)

| Thành phần | Gói miễn phí | Dùng thực tế của demo | Chi phí |
|---|---|---|---|
| VM e2-micro, us-west1 | 1 máy/tháng, 30 GB đĩa standard, IP ngoài | 1 máy, 30 GB | 0 đ |
| Cloud Run runner (1 vCPU, 2 GiB) | 180.000 vCPU-giây + 360.000 GiB-giây/tháng | Khoảng 50 giờ chạy/tháng, tương đương 150 phiên Runbox 20 phút | 0 đ |
| Artifact Registry | 0,5 GB | Image runner khoảng 0,6–0,8 GB (giữ 2 bản) | khoảng 1.000–3.000 đ |
| Băng thông ra (Standard tier) | 200 GB/tháng | Vài GB | 0 đ |
| Neon (4 project Free) | 100 CU-giờ, 0,5 GB mỗi project | App để DB ngủ khi rảnh | 0 đ |
| AI (Anthropic) | — | Theo ngân sách đặt trong Portal | do doanh nghiệp trả |

Tổng hạ tầng: **dưới 5.000 đ/tháng**. Nên đặt **Budget alert** (Billing → Budgets & alerts, ví dụ 50.000 đ) để được báo khi có gì vượt dự kiến.

## Ứng dụng không chạy ngầm vô ích

- **Worker:** ngủ tới khi có job đến hạn, tối đa `Worker__IdlePollSeconds` (3600 giây). Job do app tạo ra (webhook, nút bấm) đánh thức worker ngay.
- **Runbox:** chỉ kiểm tra DB khi đang có phiên; ngoài ra 30 phút một lần.
- **Runner:** app thử trong workspace chỉ sống khi API còn giữ kết nối tới nó. API dừng app, hoặc API mất kết nối, thì runner tắt app. Workspace bị bỏ quên được tự xóa sau 30 phút. Cloud Run tắt instance khi không còn request.
- **Trang đang mở:** nhận thay đổi qua một luồng sự kiện (`/v1/stream`), không hỏi lại định kỳ. Đóng tab là ngắt luồng.

## 1. Database Neon (4 project)

Cả 4 project đã được tạo sẵn ở **AWS US West 2 (Oregon)**, Postgres 17, database `prq`, role `prq_owner`:

| Project Neon | Biến cấu hình | Module |
|---|---|---|
| `prq-identity` | `ConnectionStrings__Identity` | Người dùng, phiên, quyền, nhật ký, hạn mức |
| `prq-projects` | `ConnectionStrings__Projects` | Repository, PR, webhook, bản đồ dự án, cấu hình và lượt gọi AI |
| `prq-review` | `ConnectionStrings__Review` | Yêu cầu, phát hiện, phương án sửa, phê duyệt |
| `prq-execution` | `ConnectionStrings__Execution` | Lượt chạy, Runbox, hàng đợi job, khóa mã hóa, khóa bí mật |

Với mỗi project: Neon Console → project → **Connect** → database `prq`, role `prq_owner`, **tắt Connection pooling** → chép host và mật khẩu vào chuỗi:

```text
Host=<endpoint>.<cell>.us-west-2.aws.neon.tech;Port=5432;Database=prq;Username=prq_owner;Password=<mật khẩu>;SSL Mode=Require;Keepalive=30
```

Migration chạy tự động mỗi lần deploy, trên đúng project của từng module. Muốn dùng một DB duy nhất (ví dụ khi cài trong công ty) thì chỉ đặt `ConnectionStrings__Postgres`.

## 2. GitHub OAuth App

GitHub → **Settings → Developer settings → OAuth Apps → New OAuth App**:

- Homepage URL: `https://<domain>`
- Authorization callback URL: `https://<domain>/v1/auth/github/callback`

Chép **Client ID** và tạo một **Client secret**. Mục **Expire user access tokens** bật hay tắt đều được: app tự làm mới token có hạn bằng refresh token. Không cần token cá nhân: mỗi người dùng đăng nhập bằng GitHub của chính họ, và app làm việc theo quyền của họ.

## 3. Tạo hạ tầng Google Cloud (một lệnh trong Cloud Shell)

Cần một project Google Cloud đã gắn tài khoản thanh toán (gói miễn phí vẫn yêu cầu). Nên dùng **project riêng** cho app này: gói miễn phí tính theo tài khoản thanh toán nên không tốn thêm, và không đụng tới cấu hình của app khác. Nếu tài khoản thanh toán đã có máy e2-micro khác chạy cả tháng thì máy của app này sẽ bị tính tiền; Cloud Run và Artifact Registry dùng chung phần miễn phí với các service khác trên cùng tài khoản. Mở [Cloud Shell](https://shell.cloud.google.com), chạy:

```bash
gh auth login     # đăng nhập GitHub CLI; script dùng phiên này để tự đặt secret và biến cho repo
gh api repos/vqviet03/pr-quality-api/contents/deploy/vm/gcp-create.sh -H 'Accept: application/vnd.github.raw' > gcp-create.sh
bash gcp-create.sh <project-id>     # mặc định zone us-west1-b (Oregon: miễn phí e2-micro, cùng vùng với Neon)
```

Nếu không muốn dùng `gh`: mở file `deploy/vm/gcp-create.sh` trên GitHub, bấm **Download raw file**, rồi dùng menu **Upload** của Cloud Shell. Khi đó script in ra các giá trị để bạn tự dán vào GitHub.

Script tự làm (chạy lại được, không tạo trùng):
- Bật các API: Compute Engine, Cloud Run, Artifact Registry, IAM, Workload Identity.
- Tạo 3 service account:
  - `prq-vm`: danh tính của VM, chỉ được gọi runner.
  - `prq-runner`: danh tính của runner, không có quyền gì.
  - `prq-deploy`: dùng cho GitHub Actions, được deploy Cloud Run và đẩy image.
- Tạo Artifact Registry `prq`, tự xóa image cũ (giữ 2 bản mới nhất).
- Tạo Workload Identity Federation: chỉ workflow của repo `vqviet03/pr-quality-api` trên nhánh `main` mới lấy được quyền của `prq-deploy`. Không có khóa Google nào lưu trong GitHub.
- Cấp IP tĩnh. Mở firewall 80/443 cho người dùng và 22 cho workflow deploy (chỉ chấp nhận khóa).
- Tạo VM e2-micro (Ubuntu 24.04 minimal, 30 GB đĩa standard). Lần khởi động đầu, VM:
  - cài Docker;
  - tạo user `deploy` chỉ đăng nhập bằng khóa SSH riêng (khóa nằm trong `~/.prq-deploy` của Cloud Shell);
  - thêm 2 GB swap.
- Đặt (hoặc in ra) các secret `VM_HOST`, `VM_USER`, `VM_SSH_KEY`, `VM_KNOWN_HOSTS` và các biến `GCP_PROJECT`, `GCP_REGION`, `GCP_WIF_PROVIDER`, `GCP_DEPLOY_SA`, `GCP_RUNNER_SA`, `GCP_VM_SA`.

Sau đó tạo bản ghi **A** cho domain trỏ về IP mà script in ra. Chưa có domain thì tạm dùng `<IP>.sslip.io`.

**Hai địa chỉ (tùy chọn):** web và API có thể có tên riêng, ví dụ `cqe.eeslern.com` cho web và `api-cqe.eeslern.com` cho API. Tạo bản ghi A cho cả hai, cùng trỏ về IP của VM, và đặt trong `PRQ_ENV_FILE`:

```text
PRQ_DOMAIN=cqe.eeslern.com
PRQ_API_DOMAIN=api-cqe.eeslern.com
App__PublicApiUrl=https://cqe.eeslern.com
App__FrontendUrl=https://cqe.eeslern.com
App__WebhookBaseUrl=https://api-cqe.eeslern.com
```

- **Trình duyệt chỉ dùng địa chỉ web.** Caddy chuyển `/v1` vào API ngay trên VM. Nhờ vậy cookie đăng nhập, luồng realtime và preview Runbox cùng một nguồn, và callback OAuth vẫn là `https://cqe.eeslern.com/v1/auth/github/callback`.
- **Địa chỉ API** chỉ trả `/v1/*` và `/healthz`. Webhook mà app cài lên GitHub dùng địa chỉ này.
- **Ẩn IP:** cả hai bản ghi A đều trả IP của VM, nên ai tra DNS cũng thấy. Muốn ẩn IP, chuyển DNS của domain sang Cloudflare và bật proxy (biểu tượng đám mây màu cam) cho cả hai bản ghi. Sau đó giới hạn firewall cổng 80/443 chỉ cho dải IP của Cloudflare.

**Web trên Vercel (bắt buộc với image `api`):** image `api` không còn chứa Portal, nên Portal phải nằm trên Vercel và VM chỉ chạy API. (Muốn mọi thứ trên một máy thì dùng target `allinone`.) Repo `pr-quality-web` có sẵn `vercel.json`: Vercel build Portal và chuyển tiếp `/v1/*` sang `https://api-cqe.eeslern.com`.
- **DNS:** `cqe` là **CNAME** tới `cname.vercel-dns.com` (hoặc theo giá trị Vercel hiển thị khi thêm domain). `api-cqe` là **A** tới IP của VM.
- **`PRQ_ENV_FILE`:** bỏ dòng `PRQ_DOMAIN`. Giữ `PRQ_API_DOMAIN=api-cqe.eeslern.com`, `App__PublicApiUrl=https://cqe.eeslern.com`, `App__FrontendUrl=https://cqe.eeslern.com` và `App__WebhookBaseUrl=https://api-cqe.eeslern.com`.
- **Callback OAuth** vẫn là `https://cqe.eeslern.com/v1/auth/github/callback`. Vercel chuyển nó vào API. Với trình duyệt, cookie đăng nhập và luồng realtime vẫn cùng một nguồn.
- **Luồng realtime:** Vercel có thể cắt kết nối giữ lâu. Portal tự kết nối lại và nhận tiếp từ sự kiện cuối, nên không mất thông báo.
- **IP của VM:** trình duyệt không bao giờ gọi thẳng VM. Tuy vậy bản ghi `api-cqe` vẫn công khai IP. Muốn ẩn hẳn IP, xem ghi chú Cloudflare ở trên.
- **Gói Hobby:** Vercel chỉ cho phép dùng gói Hobby cho mục đích phi thương mại. Dùng trong công ty thì cần gói Pro.

## Lưu file trên Neon Object Storage (tùy chọn)

Ảnh chụp màn hình, trace và log của các lượt chạy thử mặc định nằm trên ổ đĩa VM (`Storage__Provider=local`). Muốn lưu trên Neon:

1. **Project ở vùng có Object Storage.** Neon chỉ hỗ trợ `aws-us-east-1`, `aws-us-east-2`, `aws-eu-central-1`, `aws-ap-southeast-1`. Các project `prq-*` của database ở `aws-us-west-2` nên file nằm ở các project riêng. Gói Free cho mỗi project 5 GB Object Storage và 5 GB băng thông ra mỗi tháng, nên app chia file ra nhiều project. Đã tạo sẵn 4 project ở `aws-ap-southeast-1`, mỗi project một bucket private `prq-artifacts` trên nhánh `main`:

   | Project | Tên trong app | Endpoint |
   | --- | --- | --- |
   | `prq-storage-1` (`sparkling-fog-26881876`) | `s1` | `https://br-wild-glitter-bin7qfbn.storage.c-5.ap-southeast-1.aws.neon.tech` |
   | `prq-storage-2` (`fragrant-dust-13170828`) | `s2` | `https://br-wandering-pond-biwj869v.storage.c-5.ap-southeast-1.aws.neon.tech` |
   | `prq-storage-3` (`withered-wave-73270796`) | `s3` | `https://br-soft-tooth-bimr9uw8.storage.c-5.ap-southeast-1.aws.neon.tech` |
   | `prq-storage-4` (`snowy-union-37886585`) | `s4` | `https://br-late-union-bi2gfpq5.storage.c-5.ap-southeast-1.aws.neon.tech` |

2. **Credential cho từng project** với quyền `storage:read` và `storage:write` (Neon Console → project → Connect → Storage, hoặc `neon credentials create --project-id <id> --scope storage:read --scope storage:write`). Secret chỉ hiện một lần.
3. Thêm vào `PRQ_ENV_FILE` dòng `Storage__Provider=s3` và một nhóm `Storage__S3__Targets__<i>__*` cho mỗi project (Name, Endpoint, Region `ap-southeast-1`, Bucket `prq-artifacts`, AccessKeyId, SecretAccessKey) như trong [`deploy/vm/env.example`](../deploy/vm/env.example), rồi deploy lại.

**Cách chia file.** File mới được rải đều lên các bucket theo khóa. Bucket nào từ chối ghi (đầy, hết hạn mức) thì file tự chuyển sang bucket kế tiếp. Khóa lưu trong DB có dạng `@s2/…` nên đọc và xóa luôn đúng bucket. Khi một bucket gần 5 GB, thêm `Storage__S3__Targets__<i>__ReadOnly=true` cho nó: file cũ vẫn xem được, file mới sang bucket khác. Cần thêm chỗ thì tạo project mới cùng vùng, thêm bucket và credential, rồi thêm một nhóm `Targets` với **tên mới** (không đổi tên nhóm cũ, vì khóa cũ dựa vào tên). Chỉ một bucket thì vẫn dùng được kiểu cũ `Storage__S3__Endpoint`, `Bucket`…

File cũ trên ổ VM không được chuyển sang; chúng hết hạn theo chính sách lưu ở **Quản trị → Lưu bằng chứng**.

## 4. Cấu hình trên GitHub

`pr-quality-api` → **Settings → Secrets and variables → Actions**:

| Loại | Tên | Giá trị |
|---|---|---|
| Secret + Variable | Các giá trị ở bước 3 | Script đã tự đặt nếu `gh` đăng nhập |
| Secret | `PRQ_ENV_FILE` | Toàn bộ nội dung cấu hình: chép [`deploy/vm/env.example`](../deploy/vm/env.example), điền domain, 4 chuỗi Neon, GitHub OAuth, Anthropic key, `Bootstrap__*` |
| Variable | `DEPLOY_ENABLED` | `true`: bật bước deploy. Khi chưa có biến này, workflow chỉ chạy test. |

Repo `pr-quality-web` không cần secret nào cho việc này: Vercel tự deploy Portal khi merge vào `main` của nó.

Không cần đặt địa chỉ hay khóa của runner: workflow tự lấy URL Cloud Run và ghi vào cấu hình của VM. VM xác thực bằng service account của chính nó. Khóa AI, OAuth secret và webhook secret cũng có thể nhập sau trong **Portal → Quản trị → Bí mật**; giá trị trong Portal được ưu tiên.

## 5. Deploy

- **Lần đầu:** Actions → **deploy** → **Run workflow**. Lần đầu mất khoảng 15 phút (image runner có Chromium). Các lần sau nhanh hơn nhờ cache.
- **Từ đó về sau:** merge PR vào `main` của `pr-quality-api` là tự deploy API và runner; merge vào `pr-quality-web` thì Vercel tự deploy Portal. Các lần deploy không chạy chồng lên nhau.

Mỗi lần deploy:
1. Chạy toàn bộ test tích hợp, gồm cả cấu hình "DB tách + runner từ xa" giống production. Test đỏ thì dừng.
2. Build image API (nhẹ) và image runner trên GitHub Actions.
3. Đẩy image runner lên Artifact Registry và deploy `prq-runner` lên Cloud Run:
   - cấu hình: tắt về 0 khi rảnh, tối đa 1 instance;
   - chỉ service account của VM được gọi;
   - workflow kiểm tra runner từ chối request ẩn danh, nếu không sẽ dừng.
4. Gửi image API lên VM, thay container. App tự migrate DB khi khởi động.
5. Chờ app healthy (tối đa 5 phút). Không healthy thì **tự rollback** về release trước và workflow báo đỏ.
6. Kiểm tra `https://<domain>/healthz`. Lỗi DNS hoặc chứng chỉ chỉ được cảnh báo.

VM giữ 3 release gần nhất (image và file compose) trong `/opt/prq/releases`.

## 6. Sau lần deploy đầu

1. Mở `https://<domain>/login/manager`, đăng nhập bằng `Bootstrap__OwnerUsername` / `Bootstrap__OwnerPassword`.
2. **Quản trị → Máy chủ Git → GitHub.com → Kiểm tra khả năng**.
3. Nhân viên đăng nhập ở `https://<domain>/login` bằng GitHub. Họ tự vào tổ chức với vai trò mặc định và chỉ thấy repo mà họ có quyền trên GitHub.
4. Xóa dòng `Bootstrap__OwnerPassword` khỏi secret `PRQ_ENV_FILE`. Bootstrap chỉ chạy khi DB chưa có tổ chức nào.

## 7. Vận hành

```bash
gcloud compute ssh prq --zone us-west1-b
cd /opt/prq
docker compose -p prq -f current/deploy/vm/compose.yaml logs -f app     # log API
bash current/deploy/vm/deploy.sh --restart                              # tạo lại container với release hiện tại
free -m && docker stats --no-stream                                     # bộ nhớ (e2-micro có 1 GB)

gcloud run services logs read prq-runner --region us-west1 --limit 50  # log runner
```

Quay lại một commit cũ: revert commit đó trên GitHub bằng một PR mới, merge là deploy lại.

## 8. Sao lưu

- **Neon:** gói Free giữ lịch sử 6 giờ để khôi phục về một thời điểm (point-in-time restore). Trước thay đổi lớn, nên tạo một branch Neon. Mọi dữ liệu và khóa mã hóa đều nằm ở đây.
- **VM:** chỉ có artifact có thời hạn (ảnh chụp, trace, log) trong volume `prq-data`. Mất VM thì chạy lại bước 3, rồi chạy workflow.
- **Runner:** không giữ gì. Workspace mất khi instance tắt; phiên Runbox đang mở thì báo "runner đã khởi động lại", người dùng mở lại phiên.

## 9. Bảo mật

- **Runner không giữ bí mật nào:**
  - không có chuỗi DB, khóa AI, token Git hay dữ liệu người dùng;
  - chỉ nhận file workspace và lệnh từ API;
  - service account của runner không có quyền gì trên Google Cloud.
- **Chỉ VM gọi được runner:**
  - Cloud Run kiểm tra ID token của Google và quyền `run.invoker`;
  - runner kiểm tra thêm token phải thuộc `prq-vm`;
  - không có khóa dùng chung nào cần lưu.
- **Code của PR chạy trong sandbox:** mỗi workspace có uid riêng, giới hạn CPU/bộ nhớ/tiến trình, và không đọc được workspace khác. Trên Cloud Run, nếu nền tảng không cho tạo network namespace, workspace vẫn ra được Internet. Nhưng nó không có gì để lấy: không có bí mật nào trên runner. `/healthz` của runner báo mức cô lập thực tế.
- **GitHub Actions không giữ khóa Google:** quyền deploy cấp qua Workload Identity, chỉ cho repo này trên nhánh `main`.
- **VM:** user `deploy` chỉ đăng nhập bằng khóa SSH nhưng thuộc nhóm `docker`, tức có quyền tương đương root, nên giữ secret `VM_SSH_KEY` cẩn thận. Host key của VM được ghim trong `VM_KNOWN_HOSTS`.

## 10. Xử lý sự cố

| Triệu chứng | Cách xử lý |
|---|---|
| Workflow báo `Missing secrets/variables` | Chạy lại `gcp-create.sh` (đã đăng nhập `gh`), hoặc đặt tay các giá trị nó in ra |
| `Unable to acquire impersonated credentials` | Workflow không chạy trên nhánh `main`, hoặc `GCP_WIF_PROVIDER` / `GCP_DEPLOY_SA` sai |
| `Runner answered 200 to an anonymous request` | Ai đó đã mở runner cho mọi người. Workflow dừng để an toàn. Chạy `gcloud run services remove-iam-policy-binding prq-runner --region us-west1 --member allUsers --role roles/run.invoker` |
| Lượt kiểm chứng báo `runner refused this API's credentials` | VM thiếu service account `prq-vm` hoặc thiếu quyền invoker. Chạy lại `gcp-create.sh`, rồi chạy workflow. |
| `Host key verification failed` | VM được tạo lại: cập nhật `VM_KNOWN_HOSTS` (chạy lại `gcp-create.sh` để in ra) |
| Release không healthy và đã rollback | Xem log trong bước Deploy của workflow. Thường do `PRQ_ENV_FILE` hoặc lỗi kết nối Neon. |
| VM chậm hoặc container bị khởi động lại | `free -m`: 1 GB RAM. Giảm `Worker__Parallelism` xuống 1. |
| Caddy không lấy được chứng chỉ | Bản ghi A chưa trỏ đúng IP, hoặc DNS chưa lan truyền |
| Neon báo hết CU-giờ | Xem **Quản trị → Tình trạng**; kiểm tra `Worker__IdlePollSeconds=3600` |

## Cài trong công ty (không dùng Google Cloud)

- **Một máy:** dùng target `allinone` của Dockerfile (API + runner trong một container, sandbox `linux` đầy đủ) với `Runner__Mode=local`.
- **Hai máy:** chạy image `runner` trên máy chạy việc với `Runner__Service__Token=<chuỗi ngẫu nhiên>`. Trên máy API đặt `Runner__Mode=remote`, `Runner__Remote__Url` và `Runner__Remote__Token` cùng chuỗi đó.

Máy chủ Git có thể là GitHub nội bộ (GitHub Enterprise Server): khai báo trong **Quản trị → Máy chủ Git**.
