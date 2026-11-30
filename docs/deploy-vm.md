# Triển khai lên một VM + Neon

Toàn bộ hệ thống chạy trên **một VM Linux** bằng Docker Compose: container `app` (API + Portal web + worker + runner) và container `caddy` (HTTPS tự động bằng Let's Encrypt). Cơ sở dữ liệu là **Neon PostgreSQL**. Không cần registry, load balancer hay dịch vụ quản lý secret.

```text
Trình duyệt ──HTTPS :443──▶ caddy ──▶ app :8080 (API, Portal, worker, runner)
                                         │  volume prq-data: workspace runner + artifact
                                         └──TLS──▶ Neon PostgreSQL (dữ liệu, hàng đợi job, khóa Data Protection)
```

## So với Cloud Run

| | VM | Cloud Run ([deploy-cloud-run.md](deploy-cloud-run.md)) |
|---|---|---|
| Sandbox runner | **Đầy đủ** (`linux`): mỗi workspace có network namespace riêng (code của PR không ra được mạng) và uid riêng | `linux-uid`: uid riêng nhưng dùng chung mạng |
| Ổ đĩa | Đĩa thật: workspace và artifact không chiếm RAM | Nằm trong RAM; artifact phải lưu trong Neon |
| Build | Build ngay trên VM, không cần registry | Cần Cloud Build và Artifact Registry phía sau |
| Chạy 24/7 | Rẻ hơn với cùng cấu hình | Phải bật CPU luôn và giữ 1 instance tối thiểu |
| Vận hành | Bạn tự cập nhật hệ điều hành và Docker | Google lo phần hạ tầng |
| Khi cập nhật | Gián đoạn vài giây đến một phút lúc thay container | Gần như không gián đoạn |

Với hệ thống này nên chọn **VM**: runner chạy code của PR, và chỉ VM mới cô lập mạng được hoàn toàn.

## 1. Chuẩn bị

- **VM:** Ubuntu 24.04 LTS, tối thiểu **2 vCPU, 8 GB RAM, 40 GB đĩa**. Ví dụ `e2-standard-2` trên Compute Engine; nhà cung cấp nào cũng được.
- **Domain** (ví dụ `prq.example.org`), có bản ghi **A** trỏ về IP tĩnh của VM. Caddy cần domain để xin chứng chỉ HTTPS.
- **Neon** và **GitHub**: làm như mục 2 và 3 của [deploy-cloud-run.md](deploy-cloud-run.md). Neon chọn region gần VM (VM ở Singapore → Neon AWS ap-southeast-1). Callback của GitHub OAuth App là `https://<domain>/v1/auth/github/callback`.

### Tạo VM trên Compute Engine (nếu dùng Google Cloud)

```bash
export PROJECT_ID=<project-id> REGION=asia-southeast1 ZONE=asia-southeast1-b
gcloud config set project $PROJECT_ID
gcloud services enable compute.googleapis.com

gcloud compute addresses create prq-ip --region $REGION
gcloud compute instances create prq \
  --zone $ZONE --machine-type e2-standard-2 \
  --image-family ubuntu-2404-lts-amd64 --image-project ubuntu-os-cloud \
  --boot-disk-size 40GB --boot-disk-type pd-balanced \
  --address prq-ip --tags prq-web \
  --no-service-account --no-scopes
gcloud compute firewall-rules create prq-allow-web --allow tcp:80,tcp:443,udp:443 --target-tags prq-web

gcloud compute addresses describe prq-ip --region $REGION --format='value(address)'   # IP để tạo bản ghi A
```

`--no-service-account --no-scopes`: VM không mang quyền nào với Google Cloud, vì app không cần.

## 2. Cài Docker

```bash
gcloud compute ssh prq --zone $ZONE         # hoặc ssh vào VM theo cách của nhà cung cấp
curl -fsSL https://get.docker.com | sudo sh
sudo usermod -aG docker $USER && newgrp docker
docker compose version
```

Nên bật cập nhật bảo mật tự động: `sudo apt-get install -y unattended-upgrades`.

## 3. Lấy mã nguồn và cấu hình

```bash
sudo mkdir -p /opt/prq && sudo chown $USER /opt/prq
git clone https://github.com/vqviet03/pr-quality-api /opt/prq/api
# Tùy chọn: build web từ một bản cụ thể thay vì nhánh main của repo web công khai
# git clone https://github.com/vqviet03/pr-quality-web /opt/prq/api/web

cd /opt/prq/api/deploy/vm
cp env.example .env
nano .env     # điền domain, chuỗi kết nối Neon, thông tin GitHub, Anthropic key, Bootstrap__*
chmod 600 .env
```

Repo API là private nên VM cần quyền đọc khi clone: dùng deploy key (SSH) hoặc fine-grained token chỉ có quyền đọc repo đó. `deploy/vm/.env` đã có trong `.gitignore`.

Các biến khác với bản Cloud Run:

| Biến | Giá trị trên VM |
|---|---|
| `PRQ_DOMAIN` | Domain của bạn (Caddy dùng để xin chứng chỉ) |
| `App__PublicApiUrl`, `App__FrontendUrl` | `https://<domain>` |
| `Runner__Sandbox` | `linux`: sandbox đầy đủ. Compose đã cấp `SYS_ADMIN` cho container `app`. |
| `Storage__Provider` | `local`: artifact lưu trong volume `prq-data` trên đĩa VM, không tốn dung lượng Neon |
| `DataProtection__Store` | `postgres`: khóa nằm trong Neon, dựng lại VM vẫn giải mã được token GitHub đã lưu |

## 4. Chạy

```bash
cd /opt/prq/api/deploy/vm
docker compose up -d --build        # lần đầu mất khoảng 10 phút (cài Chromium cho Playwright)
docker compose ps                   # app: healthy
docker compose logs app | grep -iE "migration|bootstrap"
curl -s https://<domain>/healthz    # Healthy
```

Container tự khởi động lại khi VM reboot (`restart: unless-stopped`). Migration tự chạy mỗi lần container khởi động (`--migrate`).

## 5. Sau lần chạy đầu

1. Mở `https://<domain>/login/manager`, đăng nhập bằng `Bootstrap__OwnerUsername` / `Bootstrap__OwnerPassword`.
2. **Quản trị → Máy chủ Git → GitHub.com → Kiểm tra khả năng**.
3. **Tài khoản → Liên kết GitHub**. Sau đó **Dự án → Kết nối repository** (webhook được tạo tự động).
4. **Quản trị → Tổ chức → Mời thành viên**.
5. Xóa dòng `Bootstrap__OwnerPassword` trong `.env`, rồi chạy `docker compose up -d` để áp dụng.

## 6. Cập nhật phiên bản

```bash
cd /opt/prq/api && git pull
# (nếu dùng thư mục web/: cd web && git pull && cd ..)
cd deploy/vm && docker compose up -d --build
docker image prune -f
```

Container cũ chạy tới khi image mới build xong. Thời gian gián đoạn chỉ là lúc thay container (vài giây đến một phút). Job đang chạy dở được nhận lại sau khi container mới lên. Phiên Runbox đang mở sẽ kết thúc.

## 7. Vận hành

| Việc | Lệnh |
|---|---|
| Xem log | `docker compose logs -f app` |
| Khởi động lại | `docker compose restart app` |
| Dung lượng đĩa | `docker system df`, `df -h` |
| Vào container | `docker compose exec app bash` |

Hãy theo dõi **Quản trị → Tình trạng** trong Portal: hàng đợi, lỗi AI, Runbox, máy chủ Git, dung lượng artifact.

## 8. Sao lưu

- **Neon:** tự giữ lịch sử để khôi phục về một thời điểm (point-in-time restore). Có thể tạo branch Neon trước mỗi lần cập nhật lớn. Mọi dữ liệu quan trọng và khóa Data Protection nằm ở đây.
- **VM:** chỉ cần giữ `deploy/vm/.env`. Lưu nó ở nơi an toàn ngoài VM. Volume `prq-data` chỉ chứa workspace tạm và artifact có thời hạn, mất đi chỉ mất bằng chứng cũ. Volume `caddy-data` chứa chứng chỉ; mất thì Caddy tự xin lại.
- **Dựng lại VM:** tạo VM mới, làm lại bước 2–4 với cùng `.env`, trỏ DNS về IP mới.

## 9. Bảo mật

- Firewall chỉ mở 80, 443 và SSH. Có thể chỉ cho SSH qua IAP (`gcloud compute ssh --tunnel-through-iap`) rồi đóng cổng 22.
- Code của PR chạy trong network namespace riêng: không gọi được Internet, metadata server hay Neon, và không đọc được biến môi trường của API.
- `.env` để quyền `600`. Chỉ người quản trị VM mới đọc được secret.

## 10. Xử lý sự cố

| Triệu chứng | Nguyên nhân / cách xử lý |
|---|---|
| Caddy không xin được chứng chỉ | Bản ghi A chưa trỏ đúng IP, hoặc firewall chưa mở cổng 80/443 |
| Lượt kiểm chứng báo `needs network namespaces` | Container thiếu `cap_add: [SYS_ADMIN]`, hoặc AppArmor/SELinux của VM chặn `unshare`. Kiểm tra bằng `docker compose exec app unshare -n true`. Nếu không sửa được: tạm dùng `Runner__Sandbox=linux-uid`. |
| Đăng nhập GitHub báo `redirect_uri mismatch` | Callback URL phải đúng `https://<domain>/v1/auth/github/callback` |
| Lỗi kết nối DB | Dùng host Neon không có `-pooler`, có `SSL Mode=Require`. Kiểm tra VM ra được Internet ở cổng 5432. |
| Build hết RAM | Dùng VM 8 GB, hoặc thêm swap: `sudo fallocate -l 4G /swapfile && sudo chmod 600 /swapfile && sudo mkswap /swapfile && sudo swapon /swapfile` |
| Webhook trả 401 | `Secrets__github-webhook` khác secret của webhook trên GitHub. Kết nối lại repo. |
