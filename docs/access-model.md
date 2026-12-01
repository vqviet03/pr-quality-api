# Mô hình phân quyền (mặc định và định hướng)

Thao tác trên repository = **quyền Git hiện hành của người dùng** ∩ **quyền của vai trò trong ứng dụng**. Admin hệ thống chỉnh quyền của từng vai trò ở tài khoản quản lý; mặc định như sau.

| Ai | Làm được |
|---|---|
| **Owner của repository** (quyền `admin` trên Git) | Kết nối repository, quét dự án, chỉnh trigger, cài đặt repo, kịch bản kiểm chứng, hồ sơ runner, môi trường Runbox. Cũng làm được mọi việc của dev. |
| **Dev** (quyền `write`) | Thấy các repository mình được thêm vào trên Git. Mở Runbox, xem log, dùng AI trong Runbox, sửa code với AI, chạy review thủ công, tạo, sửa, chấp thuận và dùng phương án (solution). Không đổi được cài đặt repository. |
| **Người chỉ đọc** (`read`) | Xem review, phát hiện, bằng chứng. |
| **Admin hệ thống** (tài khoản quản lý, không có danh tính Git) | Xem và theo dõi dữ liệu hệ thống (sử dụng, chi phí, tình trạng, nhật ký), chỉnh tính năng toàn hệ thống và quyền của vai trò. Không đọc hay thao tác nội dung repository. |

Quy ước khác:
- **PR đã merge** rời danh sách theo dõi và không tự được review lại; chạy thủ công thì PR được theo dõi lại. Danh sách xem được bằng bộ lọc `tracking=untracked` hoặc `all`.
- **Dashboard và báo cáo** thêm sau sẽ có tùy chọn đối tượng được xem; chưa làm.
