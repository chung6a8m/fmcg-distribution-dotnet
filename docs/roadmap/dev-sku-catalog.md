# DEV-SKU-01 — Quản lý danh mục hàng hóa (SKU)

**Phạm vi Owner yêu cầu ngày 30/11/2026:** tạo mã hàng, tên hàng, đơn vị tính, lưu và tìm lại sau khi mở lại phiên DEV. Increment đánh giá giá trị nghiệp vụ trên APP-03 hiện có, không thay đổi APP-05, REL-75, điều kiện PREPROD hoặc các gate CI. Mã DEV-SKU-01 là tên kỹ thuật của PR, không mở một roadmap nhiều increment mới.

## Dùng thử trên laptop

1. Từ checkout đã review, dùng .NET 10.0.404, Node 26 LTS và SQL Server LocalDB hiện hành; chạy `npm --prefix web ci` nếu chưa cài dependencies.
2. Khởi chạy `pwsh -NoProfile -File ./scripts/Run-App03Dev.ps1`. Nếu đã có một phiên muốn giữ, dùng Resume với RunId cũ theo [vòng đời APP-03](app-03-1b-dev-session.md).
3. Kết nối bằng mã DEV của actor nguồn Sales, mở **Danh mục → Danh mục hàng hóa** (*/work/skus*).
4. Nhập ví dụ mã SKU-001, tên Nước uống mẫu, đơn vị tính cơ sở Chai; chọn Lưu hàng hóa. Tìm theo mã, tên hoặc đơn vị.
5. Ghi lại RunId, dừng bằng `pwsh -NoProfile -File ./scripts/Run-App03Dev.ps1 -Action Stop -RunId <RunId>`. Mở lại bằng `pwsh -NoProfile -File ./scripts/Run-App03Dev.ps1 -Action Resume -RunId <RunId>`, kết nối bằng mã DEV mới và tìm SKU đã tạo. Không dùng Remove hoặc Start mới để đánh giá persistence.

## Hợp đồng nhỏ

- Dùng chính dbo.Sku và khóa duy nhất (TenantId, Code), không tạo schema/migration hoặc master song song. Mã tối đa 32 ký tự ASCII theo chuẩn mã C.1 (trim, uppercase); tên 256, BaseUom 24, chuẩn hóa Unicode NFC và khoảng trắng theo C1Validation.
- **Quyết định kỹ thuật của increment:** actor có Sales claim + grant còn hiệu lực được đọc/tạo SKU trong tenant đã xác thực của APP-03. Không tạo role mới hoặc mở route production. C1Command lưu kết quả và payload hash theo tenant/actor/command ID trong transaction của SKU; replay cùng payload không thêm dòng; trùng mã nhận 409. Tra cứu outcome chỉ trả SKU_CREATE của actor gốc; không gửi lại tự động.
- SKU mới lưu IsActive=0, hiển thị Chưa kích hoạt: chỉ mới có master và đơn vị cơ sở, chưa có quy đổi, bước số lượng, giá/chính sách, lô hoặc tồn. Không tạo các bản ghi đó và không tự đưa vào luồng bán. Không sửa/xóa/kích hoạt SKU trong increment này. Danh sách gồm cả SKU có sẵn đang hoạt động và chưa kích hoạt; filter tại client trên lần đọc API mới, không dùng localStorage làm nguồn danh mục.
- Chỉ phục hồi yêu cầu chưa rõ kết quả qua ID và payload gốc, namespace pending theo run/tenant/actor. Không ghi offline. Dùng UI shell, shared controls và semantic theme hiện hành.

## Kiểm chứng

| Kiểm chứng | Tiêu chí |
| --- | --- |
| Verify (APP-03.2/.1b, required CI) | Tạo qua HTTP thật; đối chiếu độc lập dbo.Sku, peer không có bản ghi; trùng mã, invalid, hash conflict, thiếu quyền, mất/tra lại outcome, replay sau Stop/Resume giữ nguyên ID và digest bảng Sku; kiểm thu hồi quyền, loại SKU chưa kích hoạt khỏi catalog bán. |
| VerifyWorkspace (APP-03.3, required CI) | Playwright nhập đủ ba trường, cố ý bỏ ACK sau commit, reload và tra cứu yêu cầu gốc, tìm theo tên/mã, không lộ sang peer, kiểm thu hồi grant; giữ toàn bộ journey trước đó. |
| VerifyAcceptance (APP-03.9, lệnh riêng hiện có) | Tạo SKU qua UI trước restart barrier có sẵn, mở trang mới với mã mới sau Resume, tìm và đối chiếu cùng ID, tên, UoM, trạng thái; giữ regression nghiệp vụ hiện hành. |
| Owner trên laptop | Tạo SKU tự chọn, Stop/Resume cùng RunId, tìm lại đúng ba trường; xem giao diện Light/Dark và compact thực tế. |

Lệnh: `pwsh -NoProfile -File ./scripts/Run-App03Dev.ps1 -Action Verify`, `-Action VerifyWorkspace`, `-Action VerifyAcceptance` (mỗi lệnh dùng scratch riêng của verifier, không trỏ vào phiên Owner). Evidence lần lượt trong TestResults/app03-2, app03-3 và app03-9. Các suite hiện hành và required checks giữ nguyên.

**Trạng thái ban đầu của PR:** SOURCE_CANDIDATE; local Windows/LocalDB, hosted CI, independent review và Owner evaluation chưa được xác nhận. Không dùng source hoặc test chưa chạy để công bố DEV_VERIFIED, không đóng reliability issues hay nâng trạng thái production.
