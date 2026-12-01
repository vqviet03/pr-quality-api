# Theo dõi chi phí dịch vụ

Trang **Quản trị → Chi phí** (`/admin/costs`) gom tiền và mức sử dụng của mọi tài khoản dịch vụ đã kết nối, cùng số liệu AI mà app tự ước tính.

| Mục | Nội dung |
|---|---|
| Tổng quan | Chi phí trong kỳ và so với kỳ trước; được miễn hoặc giảm trừ; tháng này kèm dự báo cuối tháng (tính theo mức trung bình 7 ngày gần nhất) và ngân sách; biểu đồ cột chồng nhóm theo dịch vụ, kết nối, hạng mục, tài nguyên, model, SKU hoặc vùng; danh sách tốn nhiều nhất; cảnh báo ngân sách. |
| Chi tiết phí | Từng dòng phí, lọc và sắp xếp được, tải CSV. Mỗi dòng có giá gốc, phần miễn và phần phải trả; tiền VND của Google hiện kèm số gốc. |
| Mức sử dụng | Token theo model và API key (theo ngày, hoặc theo giờ trong 48 giờ qua), phút Actions, giờ compute Neon, băng thông Vercel, lượng dùng Google Cloud… |
| Nơi dùng | API key, workspace, thành viên, người dùng Claude Code, project, compute, branch, VM, dịch vụ Cloud Run, repo. Mỗi mục có người tạo, thời điểm dùng gần nhất, phí tháng này và mức dùng 30 ngày; mục không dùng từ 30 ngày trở lên được đánh dấu. |
| Lịch sử | Deploy Vercel, workflow GitHub, thao tác database Neon (mỗi lần compute thức hoặc ngủ), Claude Code theo người và ngày, từng lượt gọi AI trong app, các lần đồng bộ, cảnh báo. |
| Kết nối | Thêm, sửa, tắt hoặc xóa kết nối; kiểm tra khóa; đồng bộ ngay; xem lịch sử đồng bộ. |

## Quyền

- **Xem:** `usage.view`.
- **Kết nối và đồng bộ:** `costs.manage`. Owner và admin có sẵn quyền này; migration `access.005` bổ sung cho các tổ chức đã tạo từ trước.

## Dịch vụ hỗ trợ

| Dịch vụ | Khóa cần có | Dữ liệu lấy về |
|---|---|---|
| Anthropic | Admin API key `sk-ant-admin…` (Console → Settings → Admin keys; tài khoản phải thuộc một tổ chức) | Cost report (USD theo ngày, workspace, dòng phí); token theo model, API key và workspace (theo ngày, và theo giờ trong 48 giờ qua); API key, workspace, thành viên; Claude Code theo người. |
| Vercel | Access token, kèm Team ID nếu dùng team | Billing charges dạng FOCUS theo ngày, dịch vụ và project (gói Hobby: phí bằng 0 nhưng có lượng dùng); danh sách project; mọi deploy. |
| Neon | API key (kèm Org ID nếu là khóa của tổ chức) | Bộ đếm theo kỳ của từng project, quy ra lượng dùng theo ngày giữa hai lần đồng bộ; compute kèm thời điểm hoạt động gần nhất; branch; operations. |
| Google Cloud | Không cần khóa: dùng service account của VM. Hoặc dán khóa JSON của một service account riêng. | Billing export trong BigQuery (phí và tín dụng miễn phí theo ngày, dịch vụ, SKU, project, vùng; quy đổi sang USD theo tỷ giá trong export); dịch vụ Cloud Run; VM. |
| GitHub | Fine-grained token: Plan đọc; Actions đọc trên các repo cần xem | Phí và lượng dùng theo ngày, sản phẩm, SKU và repo; lịch sử workflow run. |

Chỉ dùng các API **đọc báo cáo**, nên không làm phát sinh phí AI. Truy vấn BigQuery nằm trong mức miễn phí.

Khóa lưu trong kho secret của portal, mã hóa bằng key ring và không bao giờ trả về. Mỗi khóa có tên dạng `cost-<dịch vụ>-<id>`. Mỗi khóa được thử trước khi lưu: khóa sai không được lưu.

### Google Cloud dùng service account của VM

1. Billing → Billing export → BigQuery export → **Standard usage cost**: chọn project và tạo dataset, ví dụ `billing_export`.
2. Cấp quyền đọc cho `prq-vm@<project>.iam.gserviceaccount.com`:

```bash
P=<project-id>; SA=prq-vm@$P.iam.gserviceaccount.com
gcloud projects add-iam-policy-binding $P --member serviceAccount:$SA --role roles/bigquery.jobUser --condition None
bq add-iam-policy-binding --member=serviceAccount:$SA --role=roles/bigquery.dataViewer $P:billing_export
# Không bắt buộc: liệt kê dịch vụ Cloud Run và VM
gcloud projects add-iam-policy-binding $P --member serviceAccount:$SA --role roles/run.viewer --condition None
gcloud projects add-iam-policy-binding $P --member serviceAccount:$SA --role roles/compute.viewer --condition None
```

3. Ở trang Kết nối, chọn Google Cloud, để trống ô khóa và điền bảng `project.billing_export.gcp_billing_export_v1_…`.

Dữ liệu billing export chỉ có **từ lúc bật** và đến chậm vài giờ.

## Đồng bộ

- **Lần đầu** lấy dữ liệu của `BackfillDays` ngày gần nhất (mặc định 30, tối đa 365).
- **Các lần sau** đọc lại vài ngày gần nhất, vì dịch vụ còn sửa số liệu: Anthropic, Vercel và GitHub 3 ngày, Google 5 ngày. Dữ liệu của khoảng đó được thay mới hoàn toàn, không cộng trùng.
- **Lịch:** mỗi kết nối có chu kỳ riêng (mặc định 12 giờ), chạy bằng hàng đợi job sẵn có, không có tác vụ thăm dò liên tục. Chu kỳ dài hơn giúp database Neon được ngủ lâu hơn.
- **Lỗi một phần** chỉ thành cảnh báo trên kết nối, các phần còn lại vẫn được lưu. Ví dụ: token GitHub thiếu quyền Actions ở một repo.
- **Ngân sách:** đặt theo từng kết nối. Khi chi tiêu tháng này đạt ngưỡng cảnh báo (mặc định 80%) và khi đạt 100%, app tạo cảnh báo; mỗi ngưỡng chỉ một lần mỗi tháng.

## Cấu hình

| Khóa | Mặc định | Ý nghĩa |
|---|---|---|
| `Costs:SyncTimeoutMinutes` | 10 | Thời gian tối đa cho một lần đồng bộ |
| `Costs:HttpTimeoutSeconds` | 60 | Thời gian chờ tối đa cho mỗi lần gọi API |
| `Costs:<provider>:BaseUrl` | địa chỉ chính thức | Đi qua proxy hoặc gateway của công ty; trong test là máy chủ giả |
| `Costs:gcp:BigQueryUrl`, `RunUrl`, `ComputeUrl`, `TokenUrl`, `MetadataUrl` | địa chỉ của Google | Như trên |
