# Triển khai lên Cloud Run + Neon (mọi thứ trong một service)

> Cách khuyên dùng là [VM e2-micro + runner trên Cloud Run](deploy-vm.md): nằm trong gói miễn phí và tự deploy khi merge. Trang này mô tả cách thay thế: một Cloud Run service chạy cả API lẫn runner (target `allinone`), CPU luôn bật nên tốn phí chạy 24/7.

Toàn bộ hệ thống chạy trong **một Cloud Run service** (API + Portal web + worker + runner), cơ sở dữ liệu là **Neon PostgreSQL**. Không cần Cloud SQL, Cloud Storage, Secret Manager, Load Balancer, Memorystore hay VM.

```text
Trình duyệt ──HTTPS──▶ Cloud Run service "prq" (1 instance, CPU luôn bật)
                        ├─ ASP.NET Core API  (/v1/…, SSE, webhook GitHub)
                        ├─ Portal web tĩnh   (/, /quality/…, cùng origin → cookie, SSE, iframe Runbox)
                        ├─ Worker            (review, kiểm chứng, bản đồ dự án)
                        └─ Runner            (build/test/Playwright, Runbox — mỗi workspace một uid riêng)
                                   │
                                   └──TLS──▶ Neon PostgreSQL (dữ liệu, hàng đợi job, khóa Data Protection, artifact)
```

## Những điều cần biết trước

| Chủ đề | Cách làm khi chỉ có Cloud Run + Neon |
|---|---|
| Ổ đĩa | Ổ đĩa của Cloud Run nằm trong RAM và mất khi instance khởi động lại. Vì vậy khóa Data Protection (`DataProtection__Store=postgres`) và artifact (`Storage__Provider=postgres`) được lưu trong Neon. Workspace của runner nằm trong RAM. |
| Worker | Worker chạy nền nên cần `--no-cpu-throttling` (CPU luôn được cấp) và `--min-instances 1`. |
| Số instance | `--max-instances 1`. Phiên Runbox (ứng dụng đang chạy, Terminal, preview) nằm trong tiến trình của instance nên chưa chạy được nhiều instance. Muốn mạnh hơn thì tăng CPU/RAM. |
| Sandbox | Cloud Run không cho tạo network namespace (`unshare -n`). Dùng `Runner__Sandbox=linux-uid`: mỗi workspace chạy bằng uid riêng, có giới hạn CPU/RAM/tiến trình, không đọc được biến môi trường hay secret của API, nhưng **dùng chung mạng**. Vì vậy service phải chạy bằng service account **không có quyền IAM nào** (bước 4). |
| Secret | Lưu ở biến môi trường của Cloud Run (được mã hóa khi lưu). Ai có quyền xem cấu hình service trong project sẽ thấy giá trị. Khi cần chặt hơn, chuyển sang Secret Manager mà không phải sửa code. |
| Build image | `gcloud run deploy --source .` để Cloud Run tự build từ Dockerfile. Google dùng Cloud Build và Artifact Registry ở phía sau. Bạn không phải cấu hình gì, chỉ cần đồng ý bật API khi `gcloud` hỏi. Cloud Run bắt buộc lấy image từ một registry; đây là cách không phải quản lý registry. |
| Chi phí | Instance chạy 24/7 (2 vCPU, 4 GiB) vì CPU luôn bật. Khi rảnh, app không truy vấn DB (đặt `Worker__IdlePollSeconds=3600`) nên compute Neon tự ngủ sau 5 phút — quan trọng với gói Free (100 CU-giờ/project/tháng). |

## 1. Chuẩn bị

- Có Google Cloud project đã bật billing, đã cài `gcloud`, đã đăng nhập (`gcloud auth login`).
- Có tài khoản Neon và GitHub.
- Clone repo API, rồi clone repo web vào thư mục `web/` bên trong (target `allinone` build Portal từ đó; repo web là private nên Dockerfile không tự clone được):

```bash
git clone https://github.com/vqviet03/pr-quality-api && cd pr-quality-api
git clone https://github.com/vqviet03/pr-quality-web web   # cần quyền đọc repo web
```

Muốn build từ bản web trên máy hoặc từ một nhánh khác: chép repo web vào thư mục `web/` ngay trong repo API. Dockerfile sẽ ưu tiên `web/` nếu có.

Đặt biến dùng cho các lệnh bên dưới:

```bash
export PROJECT_ID=<project-id>
export REGION=asia-southeast1          # Singapore, gần Neon AWS ap-southeast-1
export SERVICE=prq
gcloud config set project $PROJECT_ID
gcloud services enable run.googleapis.com
export PROJECT_NUMBER=$(gcloud projects describe $PROJECT_ID --format='value(projectNumber)')
export URL=https://$SERVICE-$PROJECT_NUMBER.$REGION.run.app
echo $URL
```

URL của Cloud Run có dạng cố định `https://<service>-<project-number>.<region>.run.app`, nên biết trước được để cấu hình GitHub trước khi deploy.

## 2. Tạo database trên Neon

1. Neon Console → **New project**: chọn region **AWS Asia Pacific (Singapore)**, Postgres 16 hoặc mới hơn.
2. Tạo database `prq`. Có thể dùng role owner mặc định, hoặc tạo role `prq_owner` riêng.
3. **Connection details**: tắt **Connection pooling** để lấy endpoint trực tiếp (host **không** có `-pooler`). App dùng transaction và advisory lock khi migrate, và chỉ có một instance, nên không cần pooler.
4. Đổi chuỗi kết nối sang định dạng Npgsql:

```text
Host=ep-xxxx-xxxx.ap-southeast-1.aws.neon.tech;Port=5432;Database=prq;Username=prq_owner;Password=<mật khẩu>;SSL Mode=Require;Keepalive=30
```

Không cần chạy migration bằng tay. Container chạy với `--migrate`, có advisory lock nên mỗi file migration chỉ áp dụng một lần.

## 3. Cấu hình GitHub

**OAuth App (đăng nhập):** GitHub → Settings → Developer settings → **OAuth Apps** → New OAuth App

| Trường | Giá trị |
|---|---|
| Homepage URL | `$URL` |
| Authorization callback URL | `$URL/v1/auth/github/callback` |

Lưu lại **Client ID** và tạo **Client secret**. App xin scope `repo read:user` khi người dùng đăng nhập.

**Không cần token dùng chung.** Mỗi thao tác trên Git chạy bằng quyền mà chính người dùng cấp cho app khi đăng nhập (scope `repo read:user`):
- Người kết nối repository: tạo webhook bằng quyền admin repo của họ.
- Người phê duyệt: commit hoặc PR sửa lỗi đứng tên người đó.
- Review chạy nền (khi có webhook): dùng quyền của người đã kết nối repository.

Mỗi lần dùng token đều được ghi vào nhật ký, kèm token của ai. Nếu muốn một tài khoản máy (bot) làm việc nền, đặt `Secrets__github-app-token`. Token này chỉ được dùng khi không còn token người dùng nào phù hợp.

**Webhook secret:** tạo một chuỗi ngẫu nhiên (`openssl rand -hex 32`). Bạn không phải tự tạo webhook: khi kết nối repository, hệ thống tự tạo webhook trỏ về `$URL/v1/webhooks/<server-id>` bằng secret này.

## 4. Service account không có quyền

Code của PR chạy trong runner có thể gọi tới metadata server của Cloud Run. Vì vậy service phải chạy bằng một service account **không được cấp role nào**:

```bash
gcloud iam service-accounts create prq-run --display-name "PR Quality runtime (no roles)"
export SA=prq-run@$PROJECT_ID.iam.gserviceaccount.com
```

Không cấp thêm role nào cho tài khoản này. App không gọi API nào của Google Cloud.

## 5. Biến môi trường

```bash
cp deploy/cloudrun/env.example.yaml deploy/cloudrun/env.yaml
# điền: chuỗi kết nối Neon, $URL, LinkSigningKey, thông tin GitHub, Anthropic key, Bootstrap__*
```

`deploy/cloudrun/env.yaml` đã có trong `.gitignore`, **không commit** file này.

Các nhóm biến chính:

| Biến | Ý nghĩa |
|---|---|
| `ConnectionStrings__Postgres` | Chuỗi kết nối Neon (bước 2) |
| `App__PublicApiUrl`, `App__FrontendUrl` | `$URL` (hoặc domain riêng) |
| `Security__LinkSigningKey` | Khóa ký link tải artifact (`openssl rand -hex 32`) |
| `DataProtection__Store=postgres`, `Storage__Provider=postgres` | Lưu khóa và artifact trong Neon |
| `Worker__Enabled=true`, `Runner__Sandbox=linux-uid` | Worker và runner chạy chung instance |
| `GitHub__ClientId`, `Secrets__github-*` | Thông tin bước 3 |
| `Secrets__anthropic-api-key` | Bật provider Claude. Để trống thì review chờ tới khi có key. |
| `Bootstrap__*` | Tổ chức và tài khoản chủ sở hữu tạo ở lần chạy đầu |

## 6. Deploy

```bash
gcloud run deploy $SERVICE \
  --source . \
  --region $REGION \
  --service-account $SA \
  --allow-unauthenticated \
  --execution-environment gen2 \
  --port 8080 \
  --cpu 2 --memory 4Gi \
  --no-cpu-throttling --cpu-boost \
  --min-instances 1 --max-instances 1 \
  --concurrency 80 \
  --timeout 3600 \
  --env-vars-file deploy/cloudrun/env.yaml \
  --args="--migrate,--bootstrap,--serve"
```

- `--allow-unauthenticated`: Portal tự xác thực bằng GitHub hoặc mật khẩu quản lý. Webhook của GitHub cũng cần gọi được vào.
- `--timeout 3600`: luồng SSE của Runbox giữ kết nối lâu. Khi bị ngắt, client tự kết nối lại và phát lại theo `seq`.
- `--memory 4Gi`: Chromium, .NET và workspace của runner (nằm trong RAM) cùng dùng chung. Repo có `node_modules` lớn thì nâng lên `8Gi`.
- Lần build đầu mất khoảng 5–10 phút (cài Chromium cho Playwright).

Kiểm tra:

```bash
curl -s $URL/healthz        # Healthy
gcloud run services logs read $SERVICE --region $REGION --limit 50 | grep -iE "migration|bootstrap"
```

## 7. Sau lần deploy đầu

1. Mở `$URL/login/manager`, đăng nhập bằng `Bootstrap__OwnerUsername` / `Bootstrap__OwnerPassword`.
2. **Quản trị → Máy chủ Git → GitHub.com → Kiểm tra khả năng**: phải đạt đăng nhập, API và webhook.
3. **Tài khoản → Liên kết GitHub**, để chính tài khoản chủ sở hữu xem được repository.
4. **Dự án → Kết nối repository**: chọn repo, trigger, kịch bản kiểm chứng, hồ sơ Runbox. Webhook được tạo tự động.
5. **Quản trị → Tổ chức → Mời thành viên** bằng GitHub login.
6. **Quản trị → Nhà cung cấp AI**: kiểm tra Claude đang bật và hạn mức chi phí. **Lưu bằng chứng**: TTL ngắn giúp Neon không đầy.
7. Gỡ mật khẩu khởi tạo khỏi cấu hình service (bootstrap không chạy lại vì tổ chức đã tồn tại):

```bash
gcloud run services update $SERVICE --region $REGION --remove-env-vars Bootstrap__OwnerPassword
```

## 8. Cập nhật phiên bản

Pull code mới của repo API (và repo web nếu dùng thư mục `web/`), chạy lại đúng lệnh deploy ở bước 6. Migration mới tự áp dụng khi container khởi động. Revision cũ chỉ ngừng nhận traffic khi revision mới đã sẵn sàng. Trong vài chục giây chuyển giao, hai instance cùng chạy: job đang chạy dở được nhận lại an toàn nhờ lease và fencing, còn phiên Runbox đang mở trên instance cũ sẽ kết thúc, người dùng mở lại phiên mới.

Đổi một biến môi trường mà không build lại:

```bash
gcloud run services update $SERVICE --region $REGION --update-env-vars Worker__Parallelism=3
```

Quay lại revision trước:

```bash
gcloud run revisions list --service $SERVICE --region $REGION
gcloud run services update-traffic $SERVICE --region $REGION --to-revisions <revision>=100
```

Chỉ quay lại revision cũ khi revision mới không thêm migration làm thay đổi schema theo kiểu không tương thích.

## 9. Domain riêng (tùy chọn)

Cloud Run → service → **Manage custom domains** (domain mapping) → thêm `prq.example.org`, tạo bản ghi DNS theo hướng dẫn. Sau đó cập nhật:

- `App__PublicApiUrl`, `App__FrontendUrl` = `https://prq.example.org`
- Homepage và Callback URL của GitHub OAuth App
- Repository đã kết nối: kết nối lại hoặc sửa URL webhook trên GitHub sang domain mới

## 10. Sao lưu

- Neon tự giữ lịch sử để khôi phục về một thời điểm (point-in-time restore). Thời gian giữ tùy gói. Có thể tạo branch Neon trước mỗi lần cập nhật lớn.
- Toàn bộ trạng thái (kể cả khóa Data Protection và artifact) nằm trong database, nên khôi phục database là đủ.

## 11. Xử lý sự cố

| Triệu chứng | Nguyên nhân / cách xử lý |
|---|---|
| Container không khởi động, log báo `ConnectionStrings:Postgres is required` hoặc lỗi SSL | Kiểm tra chuỗi kết nối: dùng host không có `-pooler`, có `SSL Mode=Require` |
| `Bootstrap:OwnerPassword must be at least 12 characters` | Mật khẩu khởi tạo quá ngắn |
| Đăng nhập GitHub báo `redirect_uri mismatch` | Callback URL trong OAuth App phải đúng `$URL/v1/auth/github/callback` và trùng `App__PublicApiUrl` |
| Review chạy nền báo `git_token_missing` | Người kết nối repository chưa đăng nhập lại hoặc đã mất quyền trên Git: một admin khác của repo kết nối lại |
| Webhook trả 401 | `Secrets__github-webhook` khác secret của webhook trên GitHub. Kết nối lại repo để tạo lại webhook. |
| Lượt kiểm chứng báo `needs network namespaces` | Đang để `Runner__Sandbox=linux`. Trên Cloud Run phải là `linux-uid`. |
| Instance khởi động lại, log báo hết bộ nhớ | Workspace runner và Chromium nằm trong RAM. Tăng `--memory`, giảm `Worker__Parallelism` hoặc `Runbox__MaxActivePerUser`. |
| Review không chạy | Kiểm tra `--no-cpu-throttling` và `--min-instances 1`. Xem **Quản trị → Tình trạng** (hàng đợi, lỗi AI). |
| Neon đầy dung lượng | Giảm TTL ở **Quản trị → Lưu bằng chứng**. Job dọn dẹp chạy 6 giờ một lần (`Storage__JanitorMinutes`). |
