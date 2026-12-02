# Rà soát bảo mật

Mỗi lượt review PR và mỗi lần quét repository (khi trọng tâm có `security`) chạy thêm một lượt rà soát bảo mật. Không công cụ nào đảm bảo tìm ra mọi lỗi, nên lượt này luôn ghi rõ đã kiểm tra gì, chưa kiểm tra gì, thay vì chỉ báo "không có lỗi".

## Các lớp

1. **Luật cố định** (`SecurityRules`, không dùng AI):
   - Chạy trên các dòng PR thêm vào, hoặc trên các file trong giới hạn quét.
   - Bắt các mẫu đã biết: khóa và token thật, SQL hoặc lệnh shell ghép chuỗi, `eval`, chèn HTML thô, iframe không có sandbox, tắt TLS, CORS mở cho mọi origin, hàm băm yếu, số ngẫu nhiên yếu cho bí mật, deserialize không an toàn, chuyển hướng mở, token trong localStorage.
   - Phát hiện có `Origin = "rule"`. Một lượt review sau tự đánh dấu đã sửa khi mẫu không còn trong code.
   - Thêm `prq-ignore-security` trên dòng code để chấp nhận một dòng sau khi đã xem xét.
2. **Agent bảo mật** (`security_reviewer`) làm theo thứ tự:
   1. Mô hình hóa mối đe dọa: xác định ranh giới tin cậy, nơi dữ liệu không tin cậy đi vào và nơi nó có thể gây hại.
   2. Đi qua checklist 16 loại lỗi (`SecurityChecklist`, mỗi loại gắn mã CWE). Mỗi loại phải có trạng thái `checked`, `not_applicable` hoặc `not_checked`. Loại nào agent không nhắc tới thì được ghi là `not_checked`.
   3. Mỗi rủi ro được lần theo từ nguồn tới điểm gây hại bằng các công cụ đọc code.
3. **Agent phản biện** (`security_refuter`):
   - Cố bác bỏ từng phát hiện bằng cách tìm code đã chặn lỗi đó (middleware, kiểm tra quyền, validation, code không chạy tới được).
   - Phát hiện bị bác không được báo, nhưng được liệt kê trong báo cáo cùng lý do.
4. **Tái hiện**:
   - Phát hiện bảo mật được ưu tiên đưa vào bước chạy thử.
   - Agent kiểm chứng viết test khai thác: gửi đúng đầu vào của kẻ tấn công và kỳ vọng ứng dụng từ chối. Test này thất bại chừng nào lỗ hổng còn mở, và đi qua khi bản sửa đúng.
   - Đầu vào, đầu ra, log và ảnh chụp được lưu như các bằng chứng khác.

## Dữ liệu lưu lại

- `review.findings.SecurityJson` (`SecurityDetail`):
  - CWE, loại lỗi trong checklist.
  - Nguồn dữ liệu (source) và điểm gây hại (sink), mỗi điểm có `path:line`.
  - Toàn bộ đường đi của dữ liệu.
  - Cách tấn công, điều kiện, cách sửa.
  - Độ tin cậy, kết quả kiểm tra chéo, mã luật (nếu đến từ luật cố định).
- `review.review_runs.SecurityJson` (`SecurityReport`):
  - Phạm vi đã quét.
  - Ranh giới tin cậy đã xác định.
  - Trạng thái của từng loại lỗi trong checklist.
  - Các luật cố định đã chạy.
  - Các phát hiện bị loại và lý do.
  - Số file trong phạm vi, số file đã quét, danh sách file agent đã đọc.
  - Những gì chưa được kiểm tra.

Mọi vị trí đều gắn với commit của lượt chạy, nên mở lại lúc nào cũng xem đúng được code lúc đó.

## Cấu hình

| Khóa | Mặc định | Ý nghĩa |
|---|---|---|
| `Review:Security` | `true` | Bật hoặc tắt lượt rà soát bảo mật (cả review PR lẫn quét repo). |
| `Review:SecurityToolCalls` | `20` | Số lần agent bảo mật được đọc thêm code (tối đa 30). |
| `Review:SecurityChars` | `80000` | Lượng code (diff và file) đưa thẳng vào prompt. |

Model cho hai vai trò `security_reviewer` và `security_refuter` chọn trong Admin → AI:
- Preset **balanced** dùng Sonnet.
- Preset **quality** dùng Opus.
- Preset **economy** dùng Haiku: rẻ nhưng bắt lỗi logic và lỗi quyền kém hơn rõ rệt.

## Đo chất lượng

Muốn biết agent bắt được bao nhiêu lỗi thì phải đo trên một bộ lỗi đã biết:
- Dựng bộ lỗi từ các repo cài sẵn lỗi, và từ các lỗi thật đã sửa: lấy code trước khi sửa làm mẫu có lỗi, code sau khi sửa làm mẫu an toàn.
- Chạy cùng một cấu hình model và prompt trên bộ lỗi đó.
- Theo dõi tỉ lệ bắt được lỗi theo từng loại, và tỉ lệ báo nhầm.
- Mỗi lần đổi model, đổi prompt hoặc thêm luật thì chạy lại.
