# DEV-CUSTOMER-01 — Quản lý danh mục khách hàng

**Owner yêu cầu 30/11/2026:** increment nghiệp vụ thứ hai sau [DEV-SKU-01](dev-sku-catalog.md). Bổ sung giá trị dùng hằng ngày trên APP-03 synthetic DEV hiện hành. PR #215 đã merge; việc mở increment này theo yêu cầu trực tiếp mới, không suy ra Owner đã dùng thử/accept SKU. DEV-CUSTOMER-01 là mã kỹ thuật của PR, không tạo một roadmap vận hành mới.

## Phạm vi

- Tái sử dụng **dbo.Customer**, APP-02C.1 và màn `/work/customers` đã có; giữ nguyên API, schema và khóa Customer/Outlet/ShipTo. Không thêm danh mục hoặc endpoint song song.
- Menu Danh mục → Khách hàng và địa chỉ giao; thêm/sửa mã và tên, hiển thị trạng thái, tìm theo mã/tên (không phân biệt hoa thường hoặc dấu tiếng Việt), tải lại từ API, giữ lựa chọn theo identity hiện hành. Tìm trên danh sách đã tải; chưa thiết kế phân trang hoặc search server-side. Khi offline/lỗi đọc, ghi rõ dữ liệu lần tải trước, không cho ghi mới.
- Hợp đồng C.1: Customer là bên chịu công nợ; Outlet 0..n; địa chỉ đăng ký, lựa chọn ShipTo và snapshot tách riêng. Không sửa hợp đồng địa chỉ hoặc giới hạn vùng DEV đã duyệt. Mã 32, tên 256 theo C1Validation; mã duy nhất theo tenant, optimistic concurrency bằng RowVersion, hiện hành tạo active master. Active không phải là quyền bán, policy, credit hay opening balance; không tạo đơn, sổ, tồn hoặc policy khi lưu master.
- Sales claim + grant hiện hành, tenant/actor từ identity đã xác thực, durable C1Command với same-ID replay và payload hash; không retry mù, không ghi offline, không thêm quyền hoặc route PREPROD. Không thêm xóa/ngừng kích hoạt, điện thoại, mã số thuế, hạn mức, công nợ đầu kỳ hoặc thay đổi giá/điều khoản. Các trường/hành vi đó cần phạm vi riêng; không lấy dữ liệu demo làm policy.
- Giữ nguyên giao diện shared UI, token/theme và các màn Sales hiện hữu; không thêm dependency, migration, CI workflow, gate hay timeout.

## Dùng thử trên laptop

1. Checkout main có increment sau review/merge. Nếu chưa cài web dependencies: `npm --prefix web ci`.
2. Nếu đang dùng phiên SKU, giữ RunId và dùng `pwsh -NoProfile -File ./scripts/Run-App03Dev.ps1 -Action Resume -RunId <RunId>` sau khi Stop và cập nhật source. Không Remove/Start lại phiên Owner. Với phiên mới dùng `pwsh -NoProfile -File ./scripts/Run-App03Dev.ps1`.
3. Kết nối mã Sales DEV, vào Danh mục → Khách hàng và địa chỉ giao. Chọn Thêm khách hàng; nhập mã KH-001, tên Cửa hàng thử nghiệm (hoặc mã mới chưa dùng); Lưu. Tìm theo mã, tên có dấu và không dấu. Sửa tên, kiểm tra mã và trạng thái; tạo trùng mã để thấy thông báo từ server. Có thể quản lý điểm bán/địa chỉ giao bằng chức năng C.1 sẵn có.
4. Dừng `pwsh -NoProfile -File ./scripts/Run-App03Dev.ps1 -Action Stop -RunId <RunId>`, Resume cùng RunId và đăng nhập lại bằng mã mới; tìm đúng khách đã sửa. Không nhập dữ liệu khách thật trong synthetic DEV.

## Kiểm chứng

| Lệnh hiện có | Acceptance bổ sung |
| --- | --- |
| `-Action Verify` (APP-03.2/.1b required CI) | Create/edit qua HTTP, chuẩn hóa, RowVersion mới, stale/duplicate/invalid/hash conflict, thiếu quyền, peer read/detail/outcome + SQL, độc lập đọc dòng Customer, các bảng giao dịch không đổi khi lưu master. Stop/Resume giữ ID và RowVersion; lookup + replay cả create/edit không đổi dữ liệu; deny sau revoke. Evidence trong session-review.json. |
| `-Action VerifyWorkspace` (APP-03.3 required CI) | Browser thực tạo khách; bỏ ACK sau commit, reload và lookup lệnh gốc, tìm không dấu/mã/không có kết quả, reload giữ filter, sửa tên, peer/warehouse/revoke bị giới hạn. Giữ nguyên ca SKU và luồng A/return. |
| `-Action VerifyAcceptance` (APP-03.9, lệnh riêng hiện hành) | Browser tạo khách trước restart barrier đã có; fresh page + credential mới sau Resume tìm lại cùng ID, code, name, version, active. Giữ ca SKU và toàn bộ journey gốc. |
| Owner | Tự tạo, tìm, sửa, Stop/Resume, tìm lại; thử compact Light/Dark thực tế. |

Các verifier dùng scratch riêng; không chạy với phiên Owner. Source candidate chỉ là thay đổi code và test chưa chạy, chưa phải kết quả DEV_VERIFIED. Giữ APP-05, REL-75, Issue #75, physical PREPROD, EV/P0 và production disposition hiện hành.
