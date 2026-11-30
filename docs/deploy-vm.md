# Triển khai lên VM Google Cloud + Neon (tự động deploy khi merge)

Toàn bộ hệ thống chạy trên **một VM Compute Engine** bằng Docker Compose: container `app` (API + Portal web + worker + runner) và container `caddy` (HTTPS tự động bằng Let's Encrypt). Database là **Neon PostgreSQL**. Không cần registry, load balancer hay dịch vụ quản lý secret.

```text
merge PR vào main (pr-quality-api)  ─┐
merge PR vào main (pr-quality-web)  ─┼─▶ GitHub Actions "deploy": test → đóng gói mã nguồn API + web
chạy tay (Run workflow)             ─┘        │ SSH (khóa riêng, host key cố định)
                                              ▼
                     VM: build image → thay container → chờ healthy → rollback nếu lỗi
Trình duyệt ──HTTPS──▶ caddy ──▶ app :8080 ──TLS──▶ Neon (dữ liệu, hàng đợi job, khóa Data Protection)
```

## So với Cloud Run

| | VM | Cloud Run ([deploy-cloud-run.md](deploy-cloud-run.md)) |
|---|---|---|
| Sandbox runner | **Đầy đủ** (`linux`): mỗi workspace có network namespace riêng (code của PR không ra được mạng) và uid riêng | `linux-uid`: uid riêng nhưng dùng chung mạng |
| Ổ đĩa | Đĩa thật: workspace và artifact không chiếm RAM | Nằm trong RAM; artifact phải lưu trong Neon |
| Build | Build ngay trên VM, không cần registry | Cần Cloud Build và Artifact Registry phía sau |
| Chạy 24/7 | Rẻ hơn với cùng cấu hình | Phải bật CPU luôn và giữ 1 instance tối thiểu |
| Khi deploy | Gián đoạn vài giây lúc thay container | Gần như không gián đoạn |

## Neon Free và chế độ rảnh

Gói Free cho mỗi project **100 CU-giờ/tháng** (compute 0,25 CU chạy được 400 giờ) và compute tự ngủ sau 5 phút không có truy vấn. Nếu app truy vấn liên tục, compute không bao giờ ngủ và sẽ hết hạn mức vào khoảng ngày 17 hằng tháng. Vì vậy khi không có việc, app không chạm vào DB:

- **Worker:** ngủ tới khi có job đến hạn, tối đa `Worker__IdlePollSeconds` (3600 giây trên VM). Job do chính app tạo (webhook, nút bấm) đánh thức worker ngay lập tức.
- **Runbox:** chỉ kiểm tra DB khi đang có phiên, ngoài ra 30 phút một lần.
- **Dọn artifact:** 6 giờ một lần (`Storage__JanitorMinutes`).

Đã đo trên bản chạy thử: trong nhiều phút đứng yên, app không mở kết nối nào tới DB.

## 1. Database Neon

Project **`pr-quality`** đã được tạo sẵn: region AWS Singapore, Postgres 17, database `prq`, role `prq_owner`.

Neon Console → project `pr-quality` → **Connect** → chọn branch `main`, database `prq`, role `prq_owner`, **tắt Connection pooling** → chép các giá trị vào chuỗi theo định dạng Npgsql:

```text
Host=<endpoint>.c-5.ap-southeast-1.aws.neon.tech;Port=5432;Database=prq;Username=prq_owner;Password=<mật khẩu>;SSL Mode=Require;Keepalive=30
```

Migration chạy tự động mỗi lần deploy.

## 2. GitHub OAuth App và token

Làm như mục 3 của [deploy-cloud-run.md](deploy-cloud-run.md), với callback `https://<domain>/v1/auth/github/callback`.

## 3. Tạo VM (một lệnh trong Cloud Shell)

Mở [Cloud Shell](https://shell.cloud.google.com), chạy:

```bash
gh auth login                               # đăng nhập GitHub CLI (repo private); script cũng dùng phiên này để tự đặt secret
gh api repos/vqviet03/pr-quality-api/contents/deploy/vm/gcp-create.sh -H 'Accept: application/vnd.github.raw' > gcp-create.sh
bash gcp-create.sh <project-id>             # mặc định zone asia-southeast1-b, máy e2-standard-2
```

Nếu không muốn dùng `gh`: mở file `deploy/vm/gcp-create.sh` trên GitHub, bấm **Download raw file**, rồi dùng menu **Upload** của Cloud Shell.

Script tự làm:
- Bật Compute Engine, cấp IP tĩnh, mở firewall 80/443 (người dùng) và 22 (workflow deploy, chỉ chấp nhận khóa).
- Tạo VM Ubuntu 24.04 (2 vCPU, 8 GB RAM, 40 GB đĩa). VM **không gắn service account**.
- Lần khởi động đầu: cài Docker, tạo user `deploy` chỉ đăng nhập bằng khóa SSH riêng (tạo trong `~/.prq-deploy` của Cloud Shell), thêm 4 GB swap cho lúc build.
- In ra 4 secret `VM_HOST`, `VM_USER`, `VM_SSH_KEY`, `VM_KNOWN_HOSTS`. Nếu Cloud Shell đã đăng nhập GitHub CLI (`gh auth login`), script tự đặt các secret này.

Sau đó tạo bản ghi **A** cho domain trỏ về IP mà script in ra. Chưa có domain thì tạm dùng `<IP>.sslip.io`.

## 4. Secret và biến trên GitHub

`pr-quality-api` → **Settings → Secrets and variables → Actions**:

| Loại | Tên | Giá trị |
|---|---|---|
| Secret | `VM_HOST`, `VM_USER`, `VM_SSH_KEY`, `VM_KNOWN_HOSTS` | Từ bước 3 |
| Secret | `PRQ_ENV_FILE` | Toàn bộ nội dung file cấu hình: chép [`deploy/vm/env.example`](../deploy/vm/env.example), điền domain, chuỗi Neon, thông tin GitHub, Anthropic key, `Bootstrap__*` |
| Variable | `DEPLOY_ENABLED` | `true`: bật bước deploy. Khi chưa có biến này, workflow chỉ chạy test. |

`pr-quality-web` → **Settings → Secrets and variables → Actions**:

| Loại | Tên | Giá trị |
|---|---|---|
| Secret | `DEPLOY_DISPATCH_TOKEN` | Fine-grained token chỉ cấp cho repo `pr-quality-api`, quyền **Contents: Read and write** (dùng để gửi `repository_dispatch`). Không đặt thì merge web không tự deploy. |

Mỗi lần deploy, workflow ghi `PRQ_ENV_FILE` thành `/opt/prq/.env` (quyền 600) trên VM. Muốn đổi cấu hình: sửa secret, rồi **Actions → deploy → Run workflow**.

## 5. Deploy

- **Lần đầu:** Actions → **deploy** → **Run workflow**. Lần build đầu mất khoảng 10 phút (cài Chromium cho Playwright). Các lần sau nhanh hơn nhờ cache layer của Docker trên VM.
- **Từ đó về sau:** merge PR vào `main` của `pr-quality-api` hoặc `pr-quality-web` là tự deploy. Các lần deploy không chạy chồng lên nhau.

Mỗi lần deploy:
1. Chạy toàn bộ test tích hợp. Test đỏ thì dừng, không deploy.
2. Đóng gói mã nguồn API (commit vừa merge) và web (`main` mới nhất), gửi lên VM.
3. Build image trong khi bản cũ vẫn phục vụ, rồi thay container. App tự migrate DB khi khởi động.
4. Chờ app healthy (tối đa 6 phút). Không healthy thì **tự rollback** về release trước, in log lỗi và workflow báo đỏ.
5. Kiểm tra `https://<domain>/healthz`. Lỗi DNS hoặc chứng chỉ chỉ được cảnh báo.

VM giữ 3 release gần nhất trong `/opt/prq/releases`.

## 6. Sau lần deploy đầu

1. Mở `https://<domain>/login/manager`, đăng nhập bằng `Bootstrap__OwnerUsername` / `Bootstrap__OwnerPassword`.
2. **Quản trị → Máy chủ Git → GitHub.com → Kiểm tra khả năng**. **Tài khoản → Liên kết GitHub**. **Dự án → Kết nối repository**. **Quản trị → Tổ chức → Mời thành viên**.
3. Xóa dòng `Bootstrap__OwnerPassword` khỏi secret `PRQ_ENV_FILE`. Bootstrap chỉ chạy khi DB chưa có tổ chức nào.

## 7. Vận hành

```bash
gcloud compute ssh prq --zone asia-southeast1-b
cd /opt/prq
docker compose -p prq -f current/deploy/vm/compose.yaml logs -f app     # log
bash current/deploy/vm/deploy.sh --restart                              # tạo lại container với image hiện tại
ls releases                                                             # các release đang giữ
```

Quay lại một commit cũ: revert commit đó trên GitHub bằng một PR mới, merge là deploy lại.

## 8. Sao lưu

- **Neon:** Free giữ lịch sử 6 giờ để khôi phục về một thời điểm (point-in-time restore). Trước thay đổi lớn, nên tạo một branch Neon. Mọi dữ liệu và khóa Data Protection đều nằm ở đây.
- **VM:** không có dữ liệu cần giữ. Volume `prq-data` chỉ chứa workspace tạm và artifact có thời hạn. Mất VM thì chạy lại bước 3, cập nhật 2 secret `VM_HOST` và `VM_KNOWN_HOSTS`, rồi chạy workflow.

## 9. Bảo mật

- User `deploy` chỉ đăng nhập bằng khóa SSH, nhưng thuộc nhóm `docker` nên có quyền tương đương root. Giữ secret `VM_SSH_KEY` cẩn thận.
- Host key của VM được ghim trong `VM_KNOWN_HOSTS`, nên workflow sẽ từ chối kết nối nếu có máy khác giả IP.
- VM không có service account. Code của PR chạy trong network namespace riêng: không gọi được Internet, metadata server hay Neon, và không đọc được biến môi trường của API.

## 10. Xử lý sự cố

| Triệu chứng | Cách xử lý |
|---|---|
| Workflow báo `Missing secrets` | Thiếu một trong các secret ở bước 4 |
| `Host key verification failed` | VM được tạo lại: cập nhật `VM_KNOWN_HOSTS` (chạy lại `gcp-create.sh` để in ra) |
| Release không healthy và đã rollback | Xem log trong bước Deploy của workflow. Thường do cấu hình (`PRQ_ENV_FILE`) hoặc lỗi kết nối Neon. |
| Caddy không lấy được chứng chỉ | Bản ghi A chưa trỏ đúng IP, hoặc DNS chưa lan truyền |
| Lượt kiểm chứng báo `needs network namespaces` | `docker compose exec app unshare -n true` trên VM để kiểm tra. Tạm thời có thể đặt `Runner__Sandbox=linux-uid`. |
| Neon báo hết CU-giờ | Xem **Quản trị → Tình trạng**; kiểm tra `Worker__IdlePollSeconds=3600`. Hoặc nâng lên gói Launch (trả theo dùng). |
