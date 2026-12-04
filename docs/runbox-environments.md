# Môi trường Runbox

Mỗi repository được **thiết lập một lần**. Các phiên Runbox sau dùng lại kết quả đó.

## Thiết lập lần đầu

Khi mở Runbox lần đầu cho một repository, hoặc khi bấm **Thiết lập bằng AI** ở trang dự án, app làm các bước sau:

1. **AI đọc dự án.** Gồm `package.json`, lockfile, cấu hình framework, `.env.example`, README, OpenAPI và các file gọi API (`fetch`, axios, biến `process.env`/`import.meta.env`).
2. **AI đề xuất hồ sơ môi trường:**
   - lệnh cài thư viện, build và khởi động;
   - thư mục chạy (với monorepo);
   - cổng TCP;
   - đường dẫn kiểm tra sẵn sàng;
   - biến môi trường, trong đó các URL API trỏ về máy chủ mock `{{mock}}`;
   - danh sách mock: thay cho API nào, file nào dùng, dữ liệu mẫu, các kịch bản rỗng hoặc lỗi;
   - các màn hình chính.
3. **Chạy thử** trong workspace cô lập:
   - cài thư viện (có cache theo lockfile), build, khởi động, kiểm tra sẵn sàng;
   - nếu lỗi, xem mục Tự sửa lỗi bên dưới.
4. **Lưu kết quả.** Hồ sơ nằm trong `projects.runtime_profiles`. Trạng thái và lịch sử nằm trong `execution.runbox_environments`.

Khi gọi `POST /v1/repos/{repoId}/runbox-env/setup` có thể truyền `prId` để phân tích đúng commit của PR đó. Nhờ vậy các API mà PR mới gọi tới cũng có mock.

## Tự sửa lỗi

Khi app không khởi động được, AI (vai trò `runbox_env`) đọc log và hồ sơ rồi phân loại lỗi:

- **Lỗi môi trường** (sai lệnh, thiếu biến, thiếu mock, sai cổng, hết thời gian, cài thư viện):
  - AI sửa hồ sơ rồi chạy lại, tối đa 4 lần (đặt trong **Quản trị → Máy chạy thử**, mặc định `Runner:MaxRetries`);
  - hai cách sửa đã biết (bỏ `--strictPort` khỏi lệnh Next.js, dùng lệnh trong `package.json`) chỉ là gợi ý cho AI, không tự áp dụng;
  - bản sửa được lưu cho repository nên lần sau không gặp lại;
  - mỗi lần sửa có trong lịch sử.
- **Lỗi trong code** (cú pháp, crash do code):
  - không sửa hồ sơ;
  - ghi lại file, dòng và gợi ý sửa;
  - nút **Nhờ AI sửa** trong Runbox gửi lỗi vào chat để AI đề xuất bản sửa code như bình thường.
  - Nếu lỗi nằm trong bản nháp của phiên, trạng thái môi trường của repository không bị đổi.

## Lỗi do máy chạy thử hoặc mạng

Không có lần chạy lại tự động nào mà không qua phân tích. Khi runner hoặc máy gặp lỗi (VM đang bật hoặc khởi động lại, runner bận, Spot bị thu hồi, lỗi mạng khi cài, hết RAM), agent đọc lỗi và log (`RetryAdvisor`, hoạt động `analyze_failure`) rồi chọn một trong hai hướng:

- **Hỏi người dùng** khi thử lại có thể được (mạng, quá tải). Agent nói vấn đề và gợi ý thời gian chờ. Người dùng chọn: *Chờ … rồi thử lại*, *Thử lại ngay* hoặc *Dừng*.
  - Runbox chuyển sang trạng thái `WaitingDecision` (`POST /v1/runbox/{id}/decision`).
  - Lượt chạy chuyển sang `WaitingDecision` (`POST /v1/runs/{id}/decision`), kèm thông báo ở chuông.
  - Lượt chạy do agent khởi tạo (review, kiểm chứng phát hiện, kiểm tra giải pháp) tự chờ rồi thử lại **một lần** trước, sau đó mới hỏi.
  - Không ai chọn trong 10 phút (`Runner:DecisionMinutes`) thì dừng.
- **Dừng** khi thử lại không giúp được (runner cấu hình sai, thiếu quyền, hết hạn mức). Agent ghi rõ ai cần làm gì.

Mỗi bước được thử lại tối đa theo cùng giới hạn (mặc định 4). Thiết lập môi trường chạy nền: thử lại một lần sau thời gian agent gợi ý, sau đó dừng kèm phân tích; bấm **Thiết lập lại** để chạy lại.

## Trong phiên

- **Vòng đời phiên:**
  - **Dừng phiên:** bấm nút Dừng.
  - **Rời phiên:** khi người xem cuối cùng rời Runbox, phiên vẫn chạy thêm `Runbox:LeaveGraceSeconds` (10 phút mặc định). Quay lại trong thời gian này sẽ tiếp tục dùng phiên đang chạy.
  - **Không thao tác:** phiên tự dừng sau `Runbox:IdleMinutes` (30 phút) không có thao tác nào trong phiên (bấm hoặc gõ trong preview, chat, Terminal, HTTP, áp dụng thay đổi…), kể cả khi tab vẫn mở.
  - Mỗi tab báo có mặt 15 giây một lần. Tab im lặng quá `Runbox:ViewerGraceSeconds` (3 phút; trình duyệt bị đóng đột ngột, máy ngủ) được coi là đã rời. Việc này chỉ nằm trong bộ nhớ, không ghi database.
  - Không còn giới hạn cứng 1 giờ.
- **Chỗ cần xem cho PR này:**
  - AI đọc các file PR thay đổi và liệt kê màn hình, API hoặc luồng cần kiểm tra, kèm lý do, viewport, kịch bản mock và các bước thao tác.
  - Bấm **Mở** thì Runbox tự đặt mock, route và viewport, rồi chạy các bước (click, điền, chọn, chờ) ngay trong khung xem trước.
- **Mock dữ liệu:**
  - Bảng hiện mỗi mock: thay cho API nào, file nào dùng, số lượt gọi, dữ liệu trả về.
  - Đổi kịch bản không cần khởi động lại.
  - Các lời gọi chưa có mock được liệt kê riêng.
- **Máy chủ mock:**
  - Đọc `.runbox/mocks.json` trong workspace ở mỗi request.
  - Ghi lại mọi lời gọi vào `.runbox/mock-hits.jsonl`.

## Runner

- **Cổng TCP:**
  - App nghe `127.0.0.1:$PORT`; cầu nối nội bộ chuyển socket của runner sang cổng đó.
  - Ở chế độ sandbox có network namespace, loopback được bật (cần `iproute2`, đã có trong image runner). Bên ngoài vẫn không truy cập được.
  - Riêng bước **cài thư viện và build** được ra mạng (tải gói từ registry). App khi chạy, Terminal và kịch bản kiểm chứng vẫn bị cắt mạng. Trước đây bước cài cũng bị cắt mạng nên `npm ci` báo `EAI_AGAIN` (không phân giải được tên miền registry) trên Cloud Run gen2, nơi runner tự chọn mức cô lập `linux`.
- **Giới hạn tài nguyên:**
  - Không giới hạn bộ nhớ ảo, vì V8 và WebAssembly (fetch, esbuild) cần nhiều.
  - Giới hạn CPU đủ cho bước cài thư viện và dev server chạy 1 giờ.
- **Cache thư viện:**
  - Lưu theo lockfile trên runner (`Runner:CacheEntries`, mặc định 2; không lưu cây phụ thuộc lớn hơn `Runner:CacheMaxMb`, mặc định 300 MB, vì ổ của runner trên Cloud Run là bộ nhớ).
  - Lỗi của chính máy chạy khi cài (npm `Exit handler never called`, hết bộ nhớ, hết đĩa, hết số file, mã thoát 137) được thử lại một lần rồi báo là lỗi hạ tầng runner, không gọi AI. Lỗi mạng (`ECONNRESET`, `ETIMEDOUT`…) cũng được thử lại một lần, nhưng nếu vẫn lỗi thì AI vẫn chẩn đoán, vì có thể do chính dự án tải thêm thứ gì đó khi cài. Phần cuối log debug của npm được đưa vào log khi cài lỗi.
  - Trên Cloud Run, cache mất khi instance về 0. Lần đầu sau đó sẽ cài lại.
- **Giới hạn hiện tại:**
  - Runner chỉ có Node.js. Dự án cần .NET, Python, Docker hoặc database thật sẽ được AI báo là "chưa chạy được".
  - Khi đó vẫn có thể mock toàn bộ backend để chạy phần front end.
- **Chạy thử bằng dữ liệu giả lập:** nếu repo có backend và công cụ khởi tạo dữ liệu phát triển, Runbox ưu tiên chạy chúng trong cùng workspace với app. Hồ sơ `localStack` chọn PostgreSQL, SQLite hoặc không cần DB, cùng lệnh migrate, seed và khởi động backend riêng nếu cần. Chỉ dùng dữ liệu giả lập và lệnh seed có thể chạy lại trên cùng phiên. Mỗi workspace có dữ liệu riêng và được dọn khi phiên kết thúc.
- Backend dùng `{{databaseUrl}}` cho PostgreSQL hoặc `{{databasePath}}` cho SQLite. App gọi backend từ server qua `{{backend}}`, hoặc từ trình duyệt qua đường dẫn `{{backendPath}}` nếu app hỗ trợ URL tương đối. Với repo chỉ có frontend, Runbox ưu tiên mock đã có trong repo rồi mới dùng mock HTTP cho phần còn thiếu.
