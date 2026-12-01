# PR Quality — API

Backend của **PR Quality Platform**: kết nối repository GitHub (GitHub.com và máy chủ GitHub nội bộ), nhận PR qua webhook hoặc kích hoạt thủ công, trích yêu cầu, review, kiểm chứng trên runner server (build/test/Playwright/HTTP), quản lý phát hiện, đề xuất bản sửa, **Runbox** để người dùng tự thử bản sửa, và ghi Git chỉ sau phê duyệt.

ASP.NET Core **10** · EF Core + Npgsql · PostgreSQL · Anthropic C# SDK (Claude) · Playwright (Node) cho kiểm chứng Web. Frontend: [`pr-quality-web`](../pr-quality-web).

## Cấu trúc

```text
src/PrQuality.Shared      Lỗi chuẩn, phiên người dùng, hàng đợi job (lease + fencing + checkpoint), migration theo module,
                          lưu artifact + link ký có hạn, diff/patch hash
src/PrQuality.AI          Adapter model (Claude qua SDK chính thức / fixture), vai trò agent với phạm vi dữ liệu và giới hạn,
                          fallback chỉ tới provider được phép nhận cùng loại dữ liệu, ghi chi phí mỗi lượt
src/PrQuality.Usage       Audit, usage/chi phí, hạn mức, chính sách lưu trữ                         (Usage/Audit)
src/PrQuality.Access      Tổ chức, máy chủ Git, người dùng, định danh Git, tài khoản quản lý, phiên, vai trò, lời mời
                                                                                                     (Organization/Access)
src/PrQuality.Projects    Repository, trigger, kịch bản, hồ sơ runner, PR + phiên bản, webhook, Bản đồ dự án,
                          adapter Git (GitHub REST + máy chủ giả lập dev), kiểm tra quyền repo   (Projects/Git)
src/PrQuality.Execution   Lượt kiểm chứng, Runbox (sự kiện, preview, Terminal, HTTP) — điều phối, workspace chạy qua runner
                                                                                                     (Execution/Runbox)
src/PrQuality.Runner      Hợp đồng runner, sandbox Linux cục bộ, Playwright, client runner từ xa, endpoint runner service
src/PrQuality.RunnerHost  Runner service chạy riêng (Cloud Run hoặc máy khác): không DB, không bí mật của ứng dụng
src/PrQuality.Review      Lượt review, yêu cầu, phát hiện, agent PR Reader/Reviewer/Planner/Explainer, đăng Git,
                          thông báo, tìm kiếm, hỏi đáp                                              (Review/AI)
src/PrQuality.Fixes       Phương án sửa, bản nháp (patch hash), duyệt phạm vi, kiểm thử trước/sau, phê duyệt ghi Git,
                          thao tác Git chống trùng                                                  (Fixes/Approvals)
src/PrQuality.Api         Host HTTP: phiên + CSRF, OpenAPI (/openapi/v1.json), quản trị, seed demo, phục vụ web tĩnh
src/PrQuality.Worker      Host worker riêng (job AI/kiểm chứng/bản đồ) — deploy tách khỏi API
tests/PrQuality.Tests     Kiểm thử tích hợp trên PostgreSQL thật theo các ca nghiệm thu
```

Mỗi module sở hữu `DbContext`, **schema PostgreSQL** và **migration SQL** riêng (`src/*/Migrations/<schema>.NNN_*.sql`). Có thể trỏ mỗi module tới DB/role riêng qua `ConnectionStrings:<Module>`; mặc định dùng chung instance (`ConnectionStrings:Postgres`). Chi tiết: [docs/architecture.md](docs/architecture.md).

API trả `{ data }`; lỗi `{ error: { code, message, details } }`. Không có quyền và không tồn tại trả **cùng** `404 not_found_or_forbidden` để không lộ nội dung PR.

## Chạy local

Cần .NET SDK 10, Node 22 với `playwright@1.63` (cho kịch bản Playwright), PostgreSQL (≥16; `compose.yaml` có sẵn ở cổng 5433). Runner sandbox Linux cần chạy bằng root (unshare/setpriv/prlimit); nếu không, đặt `Runner:Sandbox=none` (chỉ dùng khi dev).

```bash
docker compose up -d db                      # hoặc PostgreSQL có sẵn: role prq / prq-dev-only
./scripts/dev-reset-db.sh                    # tạo lại DB, chạy migration (--migrate) và seed demo (--seed-demo)
cd src/PrQuality.Api && dotnet run           # http://localhost:5080, môi trường Development
```

**Triển khai production (Neon làm database):** [VM e2-micro + runner trên Cloud Run](docs/deploy-vm.md) (khuyên dùng, nằm trong gói miễn phí, tự deploy khi merge) hoặc [mọi thứ trong một Cloud Run service](docs/deploy-cloud-run.md).

Dockerfile có 3 target: `api` (API + worker, không có Portal hay trình duyệt; Portal deploy riêng trên Vercel), `runner` (runner service có Node, Chromium và công cụ sandbox), `allinone` (mặc định: cả hai trong một container).

`appsettings.Development.json` chỉ chứa giá trị **dev-only** (máy chủ Git giả lập, secret webhook giả, mật khẩu seed). Production: xem `.env.example` (mọi bí mật qua kho bí mật / biến môi trường; DB chỉ lưu *tên* secret).

Dữ liệu demo: tổ chức *Ees edu*, máy chủ Git giả lập `git.ees.local` (+ một máy chủ "Legacy" không hỗ trợ bình luận inline, và mục GitHub.com chờ cấu hình OAuth), repository `ees-edu/question-bank` với PR **#128 · Nhóm câu hỏi** (nút "+ Thêm nhóm" bị cắt ở 390 px, còn `console.log` debug, CI đã chạy API scenario), 4 kịch bản (Playwright 390 px, Playwright desktop, HTTP, unit test), hồ sơ Runbox (Web/Terminal/HTTP). Provider AI mặc định là **fixture** (xác định, không gửi dữ liệu ra ngoài); Claude được bật khi có `Secrets:anthropic-api-key`.

Mô phỏng sự kiện Git (chỉ khi `FakeGit:Enabled`): `POST /v1/dev/fake-git/{pr-event|push|edit-pr|grant|check|redeliver/{id}}`.

## Kiểm thử

```bash
dotnet test        # tạo DB tạm trên localhost:5433 (PRQ_TEST_PG_ADMIN), chạy API thật + worker + runner
PRQ_TEST_DB_LAYOUT=split PRQ_TEST_RUNNER=remote dotnet test   # giống production: 4 DB + runner service riêng
```

14 ca tích hợp theo nghiệm thu (đăng nhập hai loại, quyền + thu hồi, webhook chống trùng, review/CI reuse/liên kết hai chiều, đổi commit/mô tả, sự cố AI, Bản đồ dự án, fencing job, Runbox, phê duyệt + ghi Git). CI chạy hai cấu hình: (1 DB, runner trong máy) và (4 DB, runner từ xa); lần chạy gần nhất **29/29 đạt** ở cả hai. Trạng thái từng đợt và phần chưa xác minh: [docs/delivery-status.md](docs/delivery-status.md). Vận hành: [docs/operations.md](docs/operations.md).
