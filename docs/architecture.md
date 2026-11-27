# Kiến trúc

## Ranh giới module (bounded contexts)

| Module | Schema | Sở hữu | Phụ thuộc được phép |
|---|---|---|---|
| Shared | `jobs` | Hàng đợi job, lỗi chuẩn, phiên, artifact + link ký, hash | — |
| AI | `ai` | Provider, vai trò agent, lượt agent (model, prompt version, token, chi phí) | Shared |
| Usage | `usage` | Audit, usage/chi phí, hạn mức, chính sách lưu | Shared |
| Access | `access` | Tổ chức, máy chủ Git, người dùng, định danh Git, tài khoản quản lý, phiên, vai trò, lời mời | Shared, Usage |
| Projects | `projects` (+ `fakegit` chỉ dev) | Repository, trigger, kịch bản, hồ sơ runner, PR + phiên bản, webhook, Bản đồ dự án, adapter Git | Shared, Access, Usage |
| Execution | `execution` | Lượt kiểm chứng, runner sandbox, Playwright, Runbox | Shared, Projects |
| Review | `review` | Lượt review, yêu cầu, phát hiện, đăng Git, thông báo, hỏi đáp | Shared, AI, Projects, Execution |
| Fixes | `fixes` | Phương án sửa, bản nháp (patch hash), phê duyệt, thao tác Git chống trùng | Shared, Projects, Execution, Review |

Mỗi module có `DbContext` riêng chỉ ánh xạ bảng trong schema của mình; module khác đọc qua service/interface công khai, không join chéo schema. Migration là SQL thuần nhúng trong assembly (`<schema>.NNN_*.sql`), chạy theo thứ tự bằng `--migrate` và ghi lại trong `<schema>.schema_version`. `ConnectionStrings:<Module>` cho phép tách module sang DB/role riêng.

## Luồng chính

1. **Nhận PR** — webhook (HMAC theo secret của máy chủ Git, khóa chính = delivery id → chống trùng) hoặc kích hoạt thủ công tạo `PullRequestVersion` theo `headSha`. Đổi commit/mô tả tạo phiên bản mới, review cũ được đánh dấu lỗi thời.
2. **Review** — job `review.run`: PR Reader trích yêu cầu → Reviewer tạo phát hiện có bằng chứng (file/dòng/diff) → kế hoạch kiểm chứng. Nếu CI đã chạy cùng kịch bản trên cùng commit (so `ScenarioHash` chuẩn hóa JSON) thì dùng lại, ngược lại xếp job `run.verify`.
3. **Kiểm chứng** — runner checkout đúng commit vào workspace riêng, chạy trong sandbox (`unshare -n`, `setpriv` với uid riêng mỗi workspace, `prlimit`); app web lắng nghe unix socket; Playwright (`runner-scripts/scenario.cjs`) chụp ảnh/trace; artifact có TTL.
4. **Sửa** — phương án → bản nháp có `patchHash` → (1) duyệt phạm vi → (2) kiểm thử bắt buộc trước/sau (đạt khi không hồi quy + cải thiện, hoặc phát hiện tĩnh) → (3) xác nhận ghi Git. Phê duyệt gắn với repo/baseSha/nhánh/patchHash/người duyệt; bất kỳ thay đổi nào làm phê duyệt mất hiệu lực. Ghi Git idempotent và kiểm tra lại quyền Git hiện hành ngay trước khi ghi.
5. **Runbox** — phiên 20 phút chỉ chủ sở hữu, heartbeat; Web preview cùng origin, Terminal, HTTP; sự kiện SSE có `seq` để phát lại sau khi mất kết nối.

## Hàng đợi job

Bảng `jobs.jobs` trên PostgreSQL: enqueue idempotent theo khóa, claim bằng `FOR UPDATE SKIP LOCKED` + lease (`Worker:LeaseSeconds`), **fencing token** tăng mỗi lần claim — kết quả từ worker hết lease bị từ chối. Handler ghi checkpoint để tiếp tục sau khi khởi động lại. Retry có backoff lũy thừa (tối đa 5 phút); giới hạn đồng thời theo tổ chức (`Worker:MaxConcurrentPerOrg`). Loại job: `review.run`, `run.verify`, `map.index`.

## Quyền

Thao tác trên repository = quyền Git hiện hành (hỏi máy chủ Git, cache trong phạm vi một request) ∩ quyền ứng dụng theo vai trò ∩ phê duyệt ∩ chính sách nhánh. Không có quyền và không tồn tại cùng trả `404 not_found_or_forbidden`. Mọi thao tác ghi và phê duyệt ghi audit.

## AI

Mỗi vai trò agent khai báo loại dữ liệu được gửi, công cụ, giới hạn token/lượt gọi/thời gian. Fallback chỉ tới provider được phép nhận cùng loại dữ liệu. Provider mặc định trong dev là fixture xác định; Claude dùng Anthropic C# SDK, API key lấy từ kho bí mật (DB chỉ lưu tên secret).
