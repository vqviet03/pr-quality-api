# Trạng thái bàn giao theo đợt

| Đợt | Phạm vi | Trạng thái | Xác minh |
|---|---|---|---|
| 1 | Nền tảng: tổ chức, máy chủ Git, đăng nhập GitHub (`/login`) + tài khoản quản lý (`/login/manager`), phiên, vai trò, audit | Xong | Test tích hợp đăng nhập hai loại, quyền + thu hồi; e2e đăng nhập |
| 2 | Kết nối repo, webhook chống trùng, PR + phiên bản, trigger thủ công | Xong | Test webhook trùng/giao lại, đổi commit/mô tả |
| 3 | Review: yêu cầu, phát hiện có bằng chứng, đăng Git (inline nếu máy chủ hỗ trợ) | Xong | Test review + liên kết hai chiều; e2e danh sách → chi tiết |
| 4 | Kiểm chứng: runner sandbox, Playwright, HTTP, dùng lại CI | Xong | Test CI reuse, fencing job; e2e bằng chứng |
| 5 | Sửa: phương án, bản nháp, 3 bước phê duyệt, ghi Git một lần | Xong | Test phê duyệt + ghi Git; e2e luồng sửa (desktop) |
| 6 | Runbox Web/Terminal/HTTP, SSE phát lại | Xong | Test Runbox; e2e preview 390 px, chat → mock → khởi động lại |
| 7 | Bản đồ dự án, hỏi đáp, tìm kiếm, thông báo | Xong | Test Bản đồ dự án |
| 8 | Portal quản trị, hạn mức, lưu trữ, tình trạng, đa ngôn ngữ vi/en (web) | Xong | e2e quyền admin, đổi ngôn ngữ |

Kết quả gần nhất: API **14/14** test tích hợp đạt; web e2e **17 đạt, 1 bỏ qua có chủ đích** (ghi Git chỉ chạy desktop).

## Chưa xác minh với hệ thống thật

- Đăng nhập và ghi Git với **GitHub.com / GitHub Enterprise thật**: adapter REST đã viết theo API công khai nhưng chỉ kiểm thử với máy chủ Git giả lập (cần OAuth app + GitHub App/token).
- **Claude thật**: tích hợp qua Anthropic C# SDK; test dùng provider fixture. Cần `Secrets:anthropic-api-key` để bật.
- Runner tách thành service riêng (`Runner:Mode=remote`, Cloud Run) đã xong. Chưa có: nhiều runner cùng lúc. Hiện mỗi API dùng một runner service với tối đa 1 instance; lease + fencing đã sẵn cho nhiều worker.
- Lưu artifact trên object storage (S3…): hiện chỉ có lưu cục bộ.
- Module Federation cho frontend: hiện một bundle code-split theo module.
