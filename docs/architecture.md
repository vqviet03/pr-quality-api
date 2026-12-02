# Kiến trúc

## Ranh giới module (bounded contexts)

| Module | Schema | Sở hữu | Phụ thuộc được phép |
|---|---|---|---|
| Shared | `jobs` | Hàng đợi job, lỗi chuẩn, phiên, artifact + link ký, hash | — |
| AI | `ai` | Provider, vai trò agent, lượt agent (model, prompt version, token, chi phí) | Shared |
| Usage | `usage` | Audit, usage/chi phí, hạn mức, chính sách lưu | Shared |
| Access | `access` | Tổ chức, máy chủ Git, người dùng, định danh Git, tài khoản quản lý, phiên, vai trò, lời mời | Shared, Usage |
| Projects | `projects` (+ `fakegit` chỉ dev) | Repository, trigger, kịch bản, hồ sơ runner, PR + phiên bản, webhook, Bản đồ dự án, adapter Git | Shared, Access, Usage |
| Execution | `execution` | Lượt kiểm chứng, Runbox (điều phối; workspace chạy qua runner) | Shared, Projects, Runner |
| Runner | — (không có DB) | Hợp đồng runner, sandbox cục bộ, client gọi runner từ xa, các endpoint của runner service | — |
| Review | `review` | Lượt review, yêu cầu, phát hiện, đăng Git, thông báo, hỏi đáp | Shared, AI, Projects, Execution |
| Fixes | `fixes` | Phương án sửa, bản nháp (patch hash), phê duyệt, thao tác Git chống trùng | Shared, Projects, Execution, Review |

Mỗi module có `DbContext` riêng chỉ ánh xạ bảng trong schema của mình; module khác đọc qua service/interface công khai, không join chéo schema. Migration là SQL thuần nhúng trong assembly (`<schema>.NNN_*.sql`), chạy theo thứ tự bằng `--migrate` và ghi lại trong `<schema>.schema_version`. `ConnectionStrings:<Module>` cho phép tách module sang DB/role riêng.

## Luồng chính

1. **Nhận PR** — webhook (HMAC theo secret của máy chủ Git, khóa chính = delivery id → chống trùng) hoặc kích hoạt thủ công tạo `PullRequestVersion` theo `headSha`. Đổi commit/mô tả tạo phiên bản mới, review cũ được đánh dấu lỗi thời.
2. **Review** — job `review.run`: PR Reader trích yêu cầu → Reviewer tạo phát hiện có bằng chứng (file/dòng/diff) → kế hoạch kiểm chứng. Nếu CI đã chạy cùng kịch bản trên cùng commit (so `ScenarioHash` chuẩn hóa JSON) thì dùng lại, ngược lại xếp job `run.verify`.
3. **Kiểm chứng** — API lấy đúng commit từ Git rồi gửi file sang runner. Runner tạo workspace riêng và chạy trong sandbox (`unshare -n`, `setpriv` với uid riêng mỗi workspace, `prlimit`); app web lắng nghe unix socket; Playwright (`runner-scripts/scenario.cjs`) chụp ảnh/trace và trả về dưới dạng byte. API lưu thành artifact có TTL.
4. **Sửa** — phương án → bản nháp có `patchHash` → (1) duyệt phạm vi → (2) kiểm thử bắt buộc trước/sau (đạt khi không hồi quy + cải thiện, hoặc phát hiện tĩnh) → (3) xác nhận ghi Git. Phê duyệt gắn với repo/baseSha/nhánh/patchHash/người duyệt; bất kỳ thay đổi nào làm phê duyệt mất hiệu lực. Ghi Git idempotent và kiểm tra lại quyền Git hiện hành ngay trước khi ghi.
5. **Runbox** — phiên mở cho người tạo và người có quyền chạy Runbox trên repo; dừng khi bấm Dừng, khi người xem cuối cùng rời, hoặc sau 30 phút không thao tác; Web preview cùng origin, Terminal, HTTP; sự kiện SSE có `seq` để phát lại sau khi mất kết nối.

## Chạy thử để kiểm chứng phát hiện

Khi repository đã có môi trường Runbox (lệnh cài, lệnh chạy, mock), mỗi lần review PR và mỗi lần quét repository đều chạy app thật trên dữ liệu mock:
- **Tái hiện phát hiện:** AI viết tối đa một kịch bản cho mỗi phát hiện thấy được khi chạy (màn hình, API, đầu ra chương trình). Kịch bản kiểm tra hành vi đúng, nên nó thất bại khi lỗi có thật. Thất bại thì phát hiện thành **đã kiểm chứng**, kèm ảnh chụp, trace và log. Chạy mà không thấy lỗi thì phát hiện giữ nguyên kèm ghi chú.
- **Ảnh chụp các màn hình liên quan** (máy tính và điện thoại), hiện ở tab Bằng chứng.
- Repository chưa có môi trường thì AI tự thiết lập (như lần mở Runbox đầu tiên); lần quét chờ tối đa `Review:EnvironmentWaitMinutes` (20 phút), lần review sau mới chạy được.
- Các lượt chạy (khởi động, cài thư viện, từng kịch bản, lỗi) hiện trong bảng hoạt động agent của đúng lần review hoặc quét đó, nhưng không tính vào chi phí hay số liệu AI.

## Runner

`IRunner` (project `PrQuality.Runner`) là hợp đồng giữa phần điều phối (Execution) và nơi chạy code của PR. Workspace được gọi bằng id (`run-…`, `rb-…`), không bằng đường dẫn, và mọi thao tác đi qua hợp đồng này:
- chuẩn bị, ghi, đọc và liệt kê file;
- chạy lệnh (stream từng dòng output);
- chạy app và stream log của app;
- gửi request HTTP tới app;
- chạy Playwright (trả kết quả kèm ảnh chụp và trace dạng byte);
- xóa workspace.

| `Runner:Mode` | Nơi chạy | Dùng khi |
|---|---|---|
| `local` (mặc định) | `LocalSandboxRunner` ngay trong tiến trình API/worker | Dev, một máy (`allinone`), test |
| `remote` | `RemoteRunner` gọi runner service (`PrQuality.RunnerHost`, `Runner:Remote:Url`) | Production: VM e2-micro + Cloud Run |

**Runner service** không có DB, khóa AI, token Git hay dữ liệu người dùng; nó chỉ có những file và lệnh API gửi sang. Xác thực người gọi (`/runner/v1/*`):
- `Runner:Service:Token`: chuỗi bí mật dùng chung, gửi trong header `X-Runner-Token`.
- `Runner:Service:AllowedCallers`: chỉ dùng trên Cloud Run. Cloud Run kiểm tra ID token Google trong `X-Serverless-Authorization` và quyền `run.invoker`; runner kiểm tra thêm email service account của người gọi.
- Không cấu hình gì thì mọi lời gọi bị từ chối (`503 runner_auth_not_configured`).

Header `Authorization` được để nguyên cho app đang thử.

**Không chạy vô ích:**
- App thử sống trong một request stream từ API tới runner. API dừng app hoặc API mất thì kết nối đóng và runner tắt app.
- Workspace không ai dùng trong 30 phút bị xóa.
- Trên Cloud Run, instance chỉ có CPU khi có request, và tắt về 0 khi không còn gì.

Runner khởi động lại thì workspace mất. API trả `409 runbox_not_running`, và lượt kiểm chứng đang chạy được retry qua hàng đợi job.

`Runner:Sandbox=auto` (mặc định của image runner): dùng `linux` nếu máy cho tạo network namespace, ngược lại `linux-uid`. Cloud Run gen2 cho tạo network namespace nên runner ở đó dùng `linux`. Ở mức `linux`, chỉ bước cài thư viện và build của Runbox được ra mạng. `/healthz` của runner báo mức cô lập thực tế.

## Chỉ mục code và code lặp (không dùng AI)

Mỗi repository có một chỉ mục của nhánh chính, lưu trong `projects.code_*`:
- **Dấu vân tay code:** mỗi dòng được chuẩn hóa (bỏ chú thích, khoảng trắng, đổi tên biến và giá trị về dạng chung). Mỗi chuỗi 4 dòng liên tiếp được băm, sau đó winnowing chỉ giữ giá trị nhỏ nhất trong mỗi 3 chuỗi liền nhau. Cách này bảo đảm mọi đoạn chép từ 6 dòng có nghĩa trở lên đều được bắt.
- **Hàm và class** (vị trí bắt đầu và kết thúc), cùng **tên định danh mà mỗi file nhắc tới** (dạng băm). Phần này dùng để tìm nơi gọi một hàm.

Cập nhật theo nội dung file: job `code.index` so mã nội dung (blob sha) của cây file với chỉ mục, nên chỉ tải và xử lý file mới hoặc đã đổi. Job được xếp hàng:
- khi kết nối repository;
- khi có push lên nhánh chính (webhook `push`);
- khi review thấy chỉ mục cũ.

Lần review đầu chờ chỉ mục tối đa `Code:WaitMinutes` (5 phút). Khi chờ, job thức dậy mỗi `Code:WaitPollSeconds` (20 giây). Các lần sau dùng chỉ mục hoàn chỉnh gần nhất trong lúc chỉ mục mới đang được cập nhật.

Khi review, `DuplicateFinder` làm 3 bước:
1. Lấy dấu vân tay của phần code PR thêm vào, tra trong chỉ mục ra các file nghi ngờ. Dấu vân tay xuất hiện ở hơn 8 file bị coi là mẫu chung và bỏ qua.
2. Tải tối đa 10 file nghi ngờ, so từng chuỗi dòng để biết chính xác đoạn bị chép.
3. Báo phát hiện `duplication` (`verified`) kèm vị trí ở cả hai bên. Phát hiện này cũng bắt cả trường hợp chép giữa các file trong cùng PR.

## Ngữ cảnh review (có trần token)

AI không đọc cả repository. Ngoài diff, bước review gửi kèm các đoạn do `ReviewContextBuilder` chọn bằng chỉ mục code, không dùng AI. Thứ tự ưu tiên:
1. **Test** của các hàm mà PR sửa: tìm qua tên định danh mà mỗi file nhắc tới.
2. **Định nghĩa** của những hàm và class mà code mới gọi, khi chúng nằm ngoài PR.
3. **Nơi gọi** các hàm mà PR sửa.
4. **Đoạn code tương tự** code mới: có chung dấu vân tay nhưng chưa đủ để coi là chép.

Các đoạn được xếp vào trong trần `ReviewContextTokens` (mặc định 20.000, ước tính 4 ký tự mỗi token). Đoạn nào vượt phần còn lại thì bị bỏ để đoạn nhỏ hơn vẫn vào được. Mỗi lượt review tải tối đa 10 file qua API Git.

**Công cụ đọc thêm:** reviewer được dùng 2 công cụ chỉ đọc, giới hạn ở commit đầu của PR. `read_file` trả tối đa 150 dòng; `find_symbol` tra chỉ mục và các file của PR. Số lần gọi tối đa là `ReviewToolCalls` (mặc định 6; 0 là tắt). Khi hết lượt, lượt cuối gửi `tool_choice: none` để model trả lời bằng những gì đã có. Các đoạn tự đọc được ghi vào nguồn của lượt gọi AI.

Cả hai giá trị chỉnh trong **Portal → Nhà cung cấp AI → Ngữ cảnh khi review** (bảng `ai.settings`, có ghi nhật ký).

**Cache prompt** (prompt caching của Anthropic):
- Phần đầu prompt ổn định (tóm tắt repository lấy từ bản đồ dự án, cùng nguyên tắc review) là một khối `system` riêng, có điểm cache.
- Bật thêm cache tự động ở cấp request, nên mỗi lượt gọi công cụ đọc lại các lượt trước từ cache.
- Danh sách công cụ giữ nguyên ở mọi lượt, vì đổi danh sách sẽ làm mất cache.
- Token ghi và đọc cache được ghi lại và tính giá riêng.

Đặt `AI:AnthropicBaseUrl` để gọi qua gateway hoặc proxy của công ty.

## Hàng đợi job

Bảng `jobs.jobs` trên PostgreSQL: enqueue idempotent theo khóa, claim bằng `FOR UPDATE SKIP LOCKED` + lease (`Worker:LeaseSeconds`), **fencing token** tăng mỗi lần claim — kết quả từ worker hết lease bị từ chối. Handler ghi checkpoint để tiếp tục sau khi khởi động lại. Retry có backoff lũy thừa (tối đa 5 phút); giới hạn đồng thời theo tổ chức (`Worker:MaxConcurrentPerOrg`). Loại job: `review.run`, `run.verify`, `map.index`, `code.index`, `agent.answer`, `fix.propose`, `runbox.chat`.

## Quyền và tài khoản Git

- **Không cần đăng ký.** Nhân viên đăng nhập bằng Git của công ty là được tự thêm vào tổ chức, với vai trò mặc định do staff đặt (`member.auto_joined` trong nhật ký). Mỗi máy chủ Git có công tắc "Tự thêm nhân viên". Máy chủ tắt công tắc này thì người dùng vẫn cần lời mời.
- **Thao tác trên repository** = quyền Git hiện hành của người dùng (đọc qua token của họ, mỗi request) ∩ quyền ứng dụng theo vai trò ∩ phê duyệt ∩ chính sách nhánh. Mặc định vai trò `member` có đủ quyền thao tác repo, nên Git quyết định: `read` xem, `write` chạy Runbox, duyệt và ghi bản sửa, `admin` kết nối và cấu hình repo. Staff có thể thu hẹp quyền theo vai trò trong portal.
- **Token Git** (`GitTokenResolver`):
  1. Request của người dùng thì dùng token mà chính họ cấp cho app khi đăng nhập. Commit, PR sửa lỗi và webhook đứng tên người thao tác.
  2. Việc nền (review khi có webhook, bản đồ dự án) dùng token của người đã kết nối repository.
  3. Token bot `AppTokenSecretRef` chỉ dùng nếu staff cấu hình, và chỉ khi hai nguồn trên không có.

  Nhật ký ghi lại `gitUser` và `tokenOf` cho mỗi lần ghi lên Git.
- **Token có hạn** (GitHub OAuth App bật "Expire user access tokens"):
  - Khi đăng nhập, app lưu token, thời hạn và refresh token (mã hóa).
  - `GitIdentityTokens` xin token mới 5 phút trước khi hết hạn. Refresh token chỉ dùng được một lần, nên mỗi danh tính chỉ làm mới một lần tại một thời điểm. Khi lưu, app chỉ ghi đè nếu hàng vẫn giữ refresh token vừa dùng; yêu cầu đến sau dùng luôn token mà yêu cầu trước đã lưu.
  - Khi refresh token cũng hết hạn (GitHub để 6 tháng) hoặc bị thu hồi, người dùng nhận `git_identity_required` và đăng nhập lại.
  - Token không có hạn vẫn hoạt động như cũ.
- Không có quyền và không tồn tại cùng trả `404 not_found_or_forbidden`.

## Realtime và việc chạy nền

- **Không hỏi lại server định kỳ.** Mỗi tab mở một kết nối `GET /v1/stream` (SSE). Sau mỗi lần lưu dữ liệu, interceptor của EF Core (`ChangeFeedInterceptor`) phát một tín hiệu gồm tên thực thể và các id, không kèm nội dung. Stream gom tín hiệu trong 250 ms rồi gửi; web làm mới đúng các truy vấn có URL chứa id đó, cộng các danh sách liên quan. Quyền vẫn được kiểm tra ở API khi tải lại.
- **Tab ẩn thì đóng stream.** Khi tab hiện lại, web mở lại stream và tải lại trang đang xem. Không mở trang thì không có gì chạy; lần sau mở trang sẽ thấy trạng thái hiện tại.
- **Tác vụ dài trả lời ngay.** Request trả `202` kèm trạng thái, phần việc chạy qua hàng đợi job, và kết quả tới client qua stream. Chat Runbox stream từng đoạn câu trả lời ngay khi model sinh ra (`chat.agent_delta`), rồi đến đề xuất thay đổi (`chat.agent_done`); nếu lỗi thì có `chat.agent_error`.
- **Câu trả lời AI chạy nền.** Hỏi AI về phát hiện (`POST /v1/findings/{id}/agent`) và hỏi đáp dự án (`POST /v1/ask`) trả `202` ngay kèm id của câu trả lời ở trạng thái `answering`. Job `agent.answer` stream từng đoạn chữ dưới dạng sự kiện `delta`, **chỉ gửi tới các tab của chính người hỏi**, rồi lưu câu trả lời cùng nguồn trích dẫn (`done`) hoặc lý do lỗi (`failed`).
- **Phương án sửa chạy nền.** Phương án A (tạo khi mở tab Phương án lần đầu) và các phương án yêu cầu thêm được tạo ngay ở trạng thái `Proposing`. Job `fix.propose` điền nội dung rồi chuyển sang `Proposed`, hoặc `ProposalFailed` kèm lý do.
- Khi rảnh, stream không truy vấn DB (chỉ gửi ping 25 giây một lần), nên Neon vẫn ngủ được.
- Kênh tín hiệu hiện chỉ nằm trong một tiến trình. Chạy nhiều instance API cùng lúc thì cần một kênh chung (ví dụ PostgreSQL `LISTEN/NOTIFY`), tức là chấp nhận giữ một kết nối DB luôn mở.

## AI

**Chọn model trên Portal** (Quản trị → Nhà cung cấp AI):
- Danh sách model có sẵn kèm giá niêm yết (`ModelCatalog`): Haiku 5.5, Sonnet 5.5, Opus 5.5, Fable 5.2. Staff có thể nhập model ngoài danh sách.
- Mỗi loại việc (vai trò agent) chọn model riêng. Có 3 mức chọn nhanh: Tiết kiệm (mặc định), Cân bằng, Chất lượng.
- Ước tính chi phí tháng tính theo 30 ngày dùng thật, hoặc theo mức demo khi chưa đủ dữ liệu.
- Mỗi lượt gọi được tính giá theo đúng model nó dùng, cộng token ghi/đọc cache. Giá ghi đè theo model áp dụng nếu có, rồi đến giá niêm yết, cuối cùng là giá dự phòng của provider.
- Thay đổi có hiệu lực ngay, không cần biến môi trường. Nhật ký `ai_provider.updated` ghi lại giá trị trước và sau khi đổi.

Mỗi vai trò agent khai báo loại dữ liệu được gửi, công cụ, giới hạn token/lượt gọi/thời gian. Fallback chỉ tới provider được phép nhận cùng loại dữ liệu. Provider mặc định trong dev là fixture xác định; Claude dùng Anthropic C# SDK, API key lấy từ kho bí mật (DB chỉ lưu tên secret).
