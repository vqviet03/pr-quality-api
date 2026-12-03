# Vận hành

## Tiến trình

- **API** (`PrQuality.Api`): HTTP, phiên + CSRF, SSE, phục vụ web tĩnh (`App:StaticRoot`) cùng origin.
- **Worker** (`PrQuality.Worker`): chạy job; có thể scale ngang (lease + fencing đảm bảo mỗi job một chủ). Trong dev, API tự chạy worker nhúng (`Worker:Enabled`).
- Migration: `--migrate` (chạy riêng, hoặc làm tham số khởi động `--migrate --serve`; advisory lock đảm bảo chạy một lần). Lần đầu thêm `--bootstrap` để tạo tổ chức và tài khoản chủ sở hữu.
- Triển khai: [VM + Docker Compose](deploy-vm.md) hoặc [Cloud Run](deploy-cloud-run.md), database Neon.

## Cấu hình chính

| Khóa | Ý nghĩa |
|---|---|
| `ConnectionStrings:Postgres` / `:Identity`, `:Projects`, `:Review`, `:Execution` / `:<Module>` | Một DB chung; hoặc một DB cho mỗi nhóm module (4 project Neon); hoặc riêng từng module. Thứ tự tra: module → nhóm → `Postgres`. |
| `App:FrontendUrl`, `App:PublicApiUrl`, `App:StaticRoot` | URL công khai (trình duyệt và callback OAuth), thư mục web build |
| `App:WebhookBaseUrl` | Địa chỉ Git gửi webhook tới, ví dụ `https://api-cqe.eeslern.com` (mặc định = `App:PublicApiUrl`) |
| `Security:LinkSigningKey`, `Security:SecureCookies`, `Security:SessionHours` | Ký link artifact, cookie, thời hạn phiên |
| `DataProtection:Store`, `DataProtection:KeysPath` | Nơi lưu khóa Data Protection: `postgres` (dùng chung, bền vững, dùng trên Cloud Run) hoặc thư mục trên đĩa |
| `Worker:Enabled`, `Worker:Parallelism`, `Worker:LeaseSeconds`, `Worker:MaxConcurrentPerOrg`, `Worker:SlowKinds`, `Worker:SlowParallelism` | Worker. Job chạy app (`SlowKinds`, mặc định `run.verify`, `runbox.setup`, `repo.scan`) có `SlowParallelism` luồng riêng (mặc định 2), nên review và trả lời không phải chờ chúng. |
| `Worker:IdlePollSeconds`, `Runbox:IdleCheckMinutes`, `Storage:JanitorMinutes` | Khoảng kiểm tra DB khi rảnh (mặc định 60 giây / 30 phút / 360 phút). Đặt `Worker:IdlePollSeconds` lớn (3600) khi API và worker chung một tiến trình để DB serverless (Neon) được ngủ. |
| `AI:AnthropicBaseUrl` | Gọi Claude qua gateway/proxy của công ty (mặc định API Anthropic). Mức ngữ cảnh review và số lần AI tự đọc thêm chỉnh trên Portal. |
| `Code:MaxFiles`, `Code:WaitMinutes` | Chỉ mục code: số file tối đa mỗi repository (5000; chỉ file code, bỏ `node_modules`, `dist`, file sinh tự động, file > 200 KB); thời gian review đầu tiên chờ chỉ mục (5 phút). Lần lập chỉ mục đầu tải từng file qua API Git (một lần gọi mỗi file); sau đó mỗi push chỉ tải file đổi. |
| `Runner:Mode` | `local` (workspace chạy trên máy của API) hoặc `remote` (runner service) |
| `Runner:Remote:Url`, `Runner:Remote:Token` | Địa chỉ runner service; token dùng chung nếu không dùng ID token Google (bỏ trống trên VM Google Cloud) |
| `Runner:Service:Token`, `Runner:Service:AllowedCallers`, `Runner:Service:IdleMinutes` | Phía runner service: token dùng chung, hoặc email service account được gọi (Cloud Run IAM); xóa workspace không ai dùng sau N phút (30) |
| `Runner:Root`, `Runner:Sandbox`, `Runner:Id` | Thư mục workspace, chế độ sandbox: `linux` (network namespace + uid riêng), `linux-uid` (uid riêng, chung mạng), `auto` (chọn `linux` nếu được), `none` (chỉ dev) |
| `Runbox:Enabled`, `Runbox:IdleMinutes` (30), `Runbox:MaxActivePerUser`, `Runbox:ViewerGraceSeconds` (180), `Runbox:LeaveGraceSeconds` (20), `Runbox:FirstViewerGraceSeconds` (90), `Runbox:ReaperSeconds` | Runbox: dừng sau bao lâu không thao tác, bao lâu một tab im lặng thì coi là đã rời, bao lâu sau khi người xem cuối cùng rời thì dừng |
| `Review:CiWaitMinutes` | Thời gian chờ CI trước khi tự chạy kiểm chứng |
| (PR đã merge/đóng) | Không tự review lại, kể cả khi có thay đổi hoặc job đang chờ; chỉ nút chạy thủ công mới chạy review. |
| `Review:DebounceSeconds` | Review tự động (webhook) chờ chừng này giây yên tĩnh trước khi chạy (60); push liên tiếp chỉ review commit cuối. Chạy thủ công thì chạy ngay. 0 là tắt. |
| `Code:WaitPollSeconds` | Chu kỳ kiểm tra chỉ mục code khi review đầu tiên đang chờ (20 giây) |
| `Fixes:AllowHistoryRewrite` | Mặc định `false`: không force-push |
| `Storage:Provider`, `Storage:LocalRoot`, `Storage:S3:*` | Lưu artifact (ảnh chụp, trace, log): `s3` (bucket S3, ví dụ Neon Object Storage; một bucket: `Storage:S3:Endpoint`, `Region`, `Bucket`, `AccessKeyId`, `SecretAccessKey`, hoặc biến `AWS_*` Neon cấp; nhiều bucket: `Storage:S3:Targets:<i>:{Name,Endpoint,Region,Bucket,AccessKeyId,SecretAccessKey,ReadOnly}`, file mới rải đều, bucket đầy tự chuyển sang bucket khác), `postgres` (trong DB) hoặc `local` (thư mục `Storage:LocalRoot`). Bucket để private: trình duyệt tải file qua link ký của app. |
| `Bootstrap:*` | Khởi tạo production bằng `--bootstrap`: `OrgName`, `OrgSlug`, `OwnerUsername`, `OwnerPassword`, `OwnerEmail`, `AiMonthlyBudgetUsd` (mặc định 5), `AiModel` (bỏ trống: mức Tiết kiệm, Haiku 5.5; đổi sau trên Portal), `MaxConcurrentJobs`, `RunnerCapacity`, `Region` |
| `FakeGit:Enabled`, `Seed:ManagerPassword` | **Chỉ dev** |

Bí mật (OAuth client secret, webhook secret, token bot, API key AI) đặt trong **portal staff → Khóa bí mật**: được mã hóa bằng khóa Data Protection, lưu trong DB, không bao giờ hiển thị lại và được ghi nhật ký (`secret.updated`, `secret.deleted`). Biến môi trường `Secrets__<tên>` vẫn dùng được và làm giá trị dự phòng; giá trị đặt trên portal được ưu tiên.

Mọi request thay đổi dữ liệu dưới `/v1/` đều được ghi nhật ký (`request.completed`, `request.failed`, `request.denied` cho 401/403), trừ heartbeat, đánh dấu đã đọc thông báo và webhook (webhook có bảng riêng). Thao tác có bản ghi chi tiết riêng không bị ghi trùng.

## Nhà cung cấp AI

Hỗ trợ Anthropic (Claude) và Google Gemini (Gemini Developer API). Thêm nhà cung cấp ở Quản trị → Nhà cung cấp AI:
- Chọn loại Google (Gemini) và lưu API key từ Google AI Studio vào Quản trị → Khóa bí mật với tên `gemini-api-key`.
- Mỗi nhà cung cấp có preset (Tiết kiệm, Cân bằng, Chất lượng) và giá theo từng model.
- Nhiều nhà cung cấp dùng được cùng lúc. Số ưu tiên nhỏ hơn được dùng trước; khi nhà cung cấp lỗi hoặc quá tải, app chuyển sang nhà cung cấp kế tiếp đã được phép nhận cùng loại dữ liệu.
- Gemini tự cache phần đầu prompt lặp lại, phần này được tính theo giá đọc cache. Token suy nghĩ (thinking) được tính là output.
- Có thể đi qua gateway của công ty bằng `AI:GeminiBaseUrl`.
- Giá Gemini 3.8 Flash là giá khuyến mãi đến 31/12/2026, sau đó là $1.50/$7.50. Sửa giá ở mục Nâng cao của nhà cung cấp.

### Kết quả AI phải đúng mẫu

Mọi agent (đọc PR, review, quét repo, bảo mật, lập kế hoạch kiểm thử, soạn và kiểm tra giải pháp, bản đồ dự án, môi trường Runbox, chat Runbox, trả lời câu hỏi) trả lời theo một hợp đồng JSON cố định:
- Schema của hợp đồng được gửi cho nhà cung cấp (structured outputs của Claude, `responseJsonSchema` của Gemini) và đưa vào prompt. Hợp đồng có object tự do (hồ sơ Runbox, bản vá hồ sơ) thì chỉ đưa vào prompt.
- App kiểm tra câu trả lời theo schema rồi theo luật riêng của từng vai trò: file và dòng có thật, mỗi tiêu chí có đúng một kết luận, đoạn `find` xuất hiện đúng một lần, mock và kịch bản có trong hồ sơ, kết luận phải có nguồn…
- Câu trả lời sai bị gửi lại cho AI kèm lý do, tối đa `AI:MaxRepairs` lần (mặc định 2). Mỗi lần bị từ chối hiện trong trace của agent (bước `invalid_output`).
- Sau số lần đó vẫn sai thì không dùng gì của câu trả lời: công việc chuyển sang thất bại và hiện lý do. App không tự điền giá trị mặc định thay cho AI.
- Với câu trả lời dạng stream (chat, giải thích), phần chữ đã hiện được giữ; chỉ phần JSON chi tiết sau dấu phân cách bị hỏi lại. Nếu vẫn sai, câu trả lời được đánh dấu là giả thuyết, không có nguồn, và có ghi chú lý do.

## Theo dõi

Chi phí của các tài khoản dịch vụ (Anthropic, Vercel, Neon, Google Cloud, GitHub) xem ở Quản trị → Chi phí; chi tiết ở `docs/costs.md`.

- `/admin/health` (ADM-07): DB từng module, hàng đợi (đang chờ, đang chạy, thất bại 24h, tuổi job lâu nhất), AI (lượt, lỗi, p95), Runbox, máy chủ Git, dung lượng artifact; thử lại job thất bại.
- Khi AI hoặc runner gián đoạn: dashboard và báo cáo đã lưu vẫn đọc được; job giữ trạng thái (`WaitingCi`, `WaitingQuota`, retry), không mất dữ liệu.
- Hạn mức AI/runner theo tháng (ADM-04); vượt hạn mức → review chờ ("Chờ hạn mức AI").

## Sự cố thường gặp

| Triệu chứng | Xử lý |
|---|---|
| Webhook bị từ chối 401 | Kiểm tra secret webhook của máy chủ Git trùng `Secrets:<webhookSecretRef>` |
| Job treo `Running` | Lease hết hạn sẽ tự trả về hàng đợi; xem worker còn sống không |
| Runner báo lỗi sandbox | Runner cần quyền root cho `unshare`/`setpriv`; kiểm tra `Runner:Sandbox` và `/healthz` của runner (`isolation`) |
| `409 runbox_not_running` | Runner đã khởi động lại (Cloud Run thay instance) nên workspace mất; mở lại phiên Runbox |
| Đăng nhập máy chủ Git nội bộ lỗi | ADM-08 → "Kiểm tra khả năng"; cần OAuth app và API tương thích GitHub |
| Artifact hết hạn | Theo TTL ở ADM-05; chạy lại kiểm chứng để tạo lại |

## Sao lưu

Sao lưu PostgreSQL (toàn bộ schema) và thư mục `Storage:LocalRoot` (hoặc object storage). Khóa `DataProtection` phải được sao lưu cùng, nếu không phiên hiện có sẽ mất hiệu lực.
