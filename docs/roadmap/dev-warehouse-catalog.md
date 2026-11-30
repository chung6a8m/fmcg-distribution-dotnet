# DEV-WAREHOUSE-01 — Quản lý danh mục kho

**Owner yêu cầu 30/11/2026:** thêm, sửa, tìm kho và xem trạng thái; tái sử dụng bảng hiện có; kiểm tra trùng mã, quyền, tenant isolation; giữ dữ liệu LocalDB qua Stop/Resume. Không mở nhập hàng, tồn kho hay tài chính. Tiếp sau DEV-SKU-01 và DEV-CUSTOMER-01 trên APP-03 synthetic DEV.

## Hợp đồng nhỏ

- Kho là **dbo.StockLocation** với Kind=WAREHOUSE. Cùng Id, TenantId, Code (32), IsActive, RowVersion và khóa duy nhất (TenantId, Code) đã có; không có bảng Warehouse hay cột Name trong schema hiện hành. Không thêm migration, cột, dữ liệu master song song hoặc dependency. Trong increment này chỉ nhập/sửa mã kho; tìm theo mã không phân biệt hoa thường.
- Lựa chọn kỹ thuật: tạo kho chưa kích hoạt (IsActive=0); chỉ đổi mã kho chưa kích hoạt do chức năng này tạo (có C1Command APPLIED). Kho hiện hữu/đang hoạt động chỉ đọc để giữ các mã bootstrap, tham chiếu và quy tắc nghiệp vụ; không đổi Kind, trạng thái, xóa hoặc kích hoạt. Trùng mã kiểm tra trên **mọi Kind** của StockLocation, kể cả VEHICLE và QUARANTINE. Không chọn được kho mới cho Reserve/Quota.
- APP-03 workspace API /api/synthetic/app03/warehouses: GET danh sách, POST /save, GET /commands/{id}. Warehouse claim + grant hiện hành, tenant/actor chỉ từ identity xác thực và connection đã bind; không tạo role hoặc permission production. C1Command dùng same-ID, hash và transaction với StockLocation; edit cần RowVersion; lookup chỉ đúng actor/tenant/kind. Không tự gửi lại lệnh, không ghi offline.
- UI Danh mục → Danh mục kho, mã, trạng thái và thao tác sửa khi đủ điều kiện; dùng shared controls/theme/density và API thật. Không dùng browser storage làm nguồn danh mục; chỉ giữ payload/ID chưa rõ kết quả theo run/tenant/actor.
- Không tạo/sửa StockPool, StockRight, PhysicalStockOpening/Balance/Movement, chứng từ hoặc ledger. Giữ APP-05, REL-75, Issue #75, required CI, physical PREPROD, EV/P0 và production disposition.

## Kiểm chứng

| Lệnh hiện hành | Kiểm tra bổ sung |
| --- | --- |
| Verify (APP-03.2/.1b) | HTTP create/edit, chuẩn hóa, duplicate kể cả vehicle, invalid, stale, hash conflict, active/read-only, non-warehouse, claim/grant, peer read/edit/outcome và actor outcome; SQL độc lập xác nhận đúng StockLocation, peer không có dòng, digest các bảng nghiệp vụ không đổi; cùng ID/version và replay sau Stop/Resume. |
| VerifyWorkspace (APP-03.3) | Browser nhập mã, cố ý bỏ ACK sau commit, reload/lookup, sửa, tìm, trùng mã, trạng thái, peer/actor/role checks. |
| VerifyAcceptance (APP-03.9) | Browser tạo/sửa trước restart barrier đã có; fresh page + credential mới sau Resume, tìm đúng kho cùng ID, mã, version, status. |
| Owner laptop | Tự tạo/sửa/tìm kho chưa kích hoạt, xem kho hiện có, dừng/mở lại đúng RunId. |

Các verifier tạo scratch riêng; không chạy trên phiên Owner. Chưa có bằng chứng chạy test/CI tại thời điểm tạo source candidate; không coi là DEV_VERIFIED, không giảm gate hoặc timeout.

## Dùng thử trên laptop sau review/merge

1. Checkout main mới, giữ RunId đang dùng. Nếu chưa có dependencies: `npm --prefix web ci`.
2. `pwsh -NoProfile -File ./scripts/Run-App03Dev.ps1 -Action Resume -RunId <RunId>` sau khi Stop phiên và cập nhật source. Nếu chưa có phiên, chạy script không tham số để tạo mới.
3. Kết nối mã DEV có quyền Kho, vào Danh mục → Danh mục kho. Tạo WH-001, sửa thành WH-002, tìm theo mã, xem Chưa kích hoạt; thử nhập trùng. Kho C2-MAIN hiện hữu chỉ đọc.
4. Stop và Resume cùng RunId, dùng mã truy cập mới, tìm lại WH-002. Không Remove hoặc Start mới để kiểm persistence.

Tên/địa chỉ kho và kích hoạt kho chưa thuộc phạm vi này; cần quyết định riêng nếu muốn mở rộng schema hoặc cho dùng kho trong nghiệp vụ.

## Independent review — PR #217

- F217-01: Verify now requires the two exact committed warehouse command receipts, checks the precise rejection codes, and preserves a two-tenant digest of all WAREHOUSE rows (including RowVersion) across lifecycle checkpoints. The deliberate peer VEHICLE toggle used by NextDay does not invalidate that warehouse-only digest.
- F217-02: a confirmed same-ID/different-payload conflict is a rejection, not UNKNOWN. The workspace preserves the form, clears that rejected pending request and does not offer lookup/replay of the conflicting ID as if it proved the submitted payload. VerifyWorkspace exercises an actual conflict and the generic C1 outcome route exclusion.
- Required Full CI still executes Verify and VerifyWorkspace; VerifyAcceptance is a separate existing operator/diagnostic command, not an additional claim of hosted CI acceptance. Both fixes require hosted verification on the final HEAD. No business, schema, CI gate, timeout or authorization changes.

## Closeout — 30/11/2026

- [PR #217](https://github.com/chung6a8m/fmcg-distribution-dotnet/pull/217) đã merge: reviewed source `f6675af3017d1b728ce885babc7681e667f4c81b`, main merge `5fdc6ddad2f8eb0e3f3d3f67c8f059ed06d24d60`. Merge tree đúng với tested tree `5df7cd9b15408fcea52f01b74cf6f649c50eeeba`.
- Final HEAD [Full CI attempt 1](https://github.com/chung6a8m/fmcg-distribution-dotnet/actions/runs/46381837146/attempts/1): 10/10 workflows, APP-00A 6/6 jobs, F217-01/F217-02 FIX_VERIFIED; [independent evidence receipt](https://github.com/chung6a8m/fmcg-distribution-dotnet/pull/217#issuecomment-7273627250).
- Owner báo Full CI PASS và đã trực tiếp dùng trên laptop, sau đó yêu cầu merge/closeout và chuyển sang thiết kế nhập hàng. [Owner usage record](https://github.com/chung6a8m/fmcg-distribution-dotnet/pull/217#issuecomment-7274683163). Đây là chấp nhận closeout phạm vi DEV, không tự suy ra laptop SHA, RunId hay kết quả từng ca không được cung cấp.
- **SOURCE_MERGED / OWNER_ACCEPTED_FOR_DEV_CLOSEOUT**. [Biên nhận merge/closeout](https://github.com/chung6a8m/fmcg-distribution-dotnet/pull/217#issuecomment-7274775637). Automatic [main Full CI](https://github.com/chung6a8m/fmcg-distribution-dotnet/actions/runs/46394067978) đang chạy tại thời điểm ghi; 9 companion workflows SUCCESS. Không tuyên bố MAIN_CI_VERIFIED khi APP-00A chưa kết thúc; không chạy lại CI PR hoặc yêu cầu Owner kiểm lại cùng chức năng chỉ để có thêm hồ sơ.
- Không đổi giới hạn code-only/inactive của kho, APP-05, REL-75, Issue #75, EV/P0, physical PREPROD hoặc production disposition. `VerifyAcceptance` riêng không được suy ra PASS từ required CI.
- Tiếp theo: [DEV-GOODS-RECEIPT-01 — thiết kế nhập hàng](dev-goods-receipt.md). Chưa mở implementation nhập hàng trong PR tài liệu này.
