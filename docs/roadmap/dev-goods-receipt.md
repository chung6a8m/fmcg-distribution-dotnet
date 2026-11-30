# DEV-GOODS-RECEIPT-01 — Nhập hàng vào kho (thiết kế DEV)

**Ngày:** 30/11/2026. **Trạng thái:** 01A SOURCE_MERGED / PR_CI_VERIFIED / MAIN_CI_NOT_VERIFIED; 01B SOURCE_CANDIDATE / SYNTHETIC_NONPRODUCTION / REVIEW_CI_PENDING. Owner yêu cầu merge #217, closeout danh mục kho và chuyển sang thiết kế nhập hàng, không thêm vòng kiểm chứng không cần thiết. Các lựa chọn kỹ thuật dưới đây là đề xuất để triển khai nhỏ, không phải thay đổi business baseline hay phê duyệt production. Baseline source: `5fdc6ddad2f8eb0e3f3d3f67c8f059ed06d24d60`.

## 1. Mục tiêu sử dụng

Từ phiên APP-03 đang có, nhân viên Kho mở Nhập hàng, chọn kho và SKU đủ điều kiện, nhập mã nguồn chứng từ, số lượng theo đơn vị cơ sở, lô/hạn (theo profile), đơn giá vốn, xác nhận đã nhận thực tế, ghi nhận một lần. Xem lại phiếu, tồn vật lý, giá trị tồn và lô; Stop/Resume cùng RunId vẫn tìm được nguồn đó. Không cần thêm service, container, provider hay hạ tầng.

Đầu vào: [SKU](dev-sku-catalog.md), [Customer](dev-customer-catalog.md), [Warehouse](dev-warehouse-catalog.md). Customer không phải nhà cung cấp. Không dùng Customer để biểu diễn supplier hoặc tự sinh AR/AP.

## 2. Ràng buộc từ business và source hiện hành

- [SOP-01/05](../../business/workflows/operations.md), [BR-05/06/07/16/23](../../business/business-rules.md), [POL-06/07](../../business/policies.md) và [calculation §2–3](../../business/calculations.md): master không sinh tồn; inbound có nguồn, base UoM, lot/expiry, giá vốn bình quân di động theo SKU × StockLocation; kiểm quyền, không ghi trùng, báo cáo theo nguồn.
- [IntegratedSchema.cs](../../src/FmcgDms.Api/Persistence/IntegratedSchema.cs): dùng lại Sku, StockLocation, BusinessCommand, BusinessSource/Line, LedgerEffect. StockLocation phải Kind=WAREHOUSE. Source nhập không phải Trip hoặc Customer delivery.
- [App01b1PhysicalStock.cs](../../src/FmcgDms.Api/Persistence/App01b1PhysicalStock.cs): PhysicalStockOpening bất biến; PhysicalStockBalance FK đến opening; PhysicalStockMovement ràng buộc manifest transfer, không phải bảng inbound tổng quát. Không sửa T0, không tạo manifest giả hoặc biến phiếu nhập thành hàng trả/adjustment.
- [App02DevF03Schema.cs](../../src/FmcgDms.Api/Persistence/App02DevF03Schema.cs), [App02DevF03Lots.cs](../../src/FmcgDms.Api/Persistence/App02DevF03Lots.cs), [App03OwnerReport.Sql.cs](../../src/FmcgDms.Api/Persistence/App03OwnerReport.Sql.cs): lô đầu kỳ bất biến, FEFO và báo cáo đang đọc opening và các biến động hiện có. Cần thêm inbound theo source vào tất cả projection liên quan; không chèn F03LotOpening để giả nhập sau opening.
- [App01a2CommandService.cs](../../src/FmcgDms.Api/Persistence/App01a2CommandService.cs), [App02c3Load.cs](../../src/FmcgDms.Api/Persistence/App02c3Load.cs): PhysicalStockBalance là custody; StockPool là allocation pool; APP-03 C3 thay đổi cả hai theo contract, APP-01B slice lịch sử không có cùng nghĩa. Không gộp hai đại lượng hoặc thay công thức global.

## 3. Phạm vi nhỏ và thứ tự đề xuất

| Phần | Giá trị giao được | Giới hạn |
| --- | --- | --- |
| **01A — Receipt trên cặp kho/SKU đã sẵn sàng** | Một phiếu nhiều dòng base UoM, có nguồn, lô/hạn phù hợp, post atomic, lịch sử và tồn sau nhập; dùng cặp active đã có opening/balance/pool và profile lô đã được hỗ trợ trong APP-03. | Không tự kích hoạt danh mục mới. Ưu tiên một PR end-to-end; migration nhỏ nếu bắt buộc để biểu diễn inbound và lineage. |
| **01B — Đưa danh mục tự tạo vào nhập hàng** | Từ SKU/kho do Owner tạo, chuẩn bị rõ ràng điều kiện nhận hàng, xác nhận cặp mới thực sự trống, nhập và xem tồn trên cùng RunId. | Chỉ khả năng nhận hàng; không tự cấp quyền bán, quota, giá, credit, hoặc cho phép kho có hàng đi vào luồng không được hỗ trợ. |

01A có thể dùng ngay dữ liệu mẫu hiện hữu và kiểm chứng receipt thật trong DEV trước khi sửa readiness. 01B là phần kế tiếp ngay trong cùng mục tiêu, không phải roadmap vận hành mới. Có thể gộp vào một PR nếu giữ review nhỏ và tất cả invariants dưới đây được kiểm chứng; không mở code 01B bằng cách bỏ điều kiện 01A. Không phát sinh PR tài liệu/approval lặp cho các lựa chọn kỹ thuật đã được Owner chấp nhận.

### Readiness — đề xuất cần giữ ranh giới

SKU và kho mới ở hai increment trước là IsActive=0. Không UPDATE IsActive=1 hàng loạt hoặc coi một cờ active là policy bán. C2 catalog/draft đang dựa vào active SKU và filter riêng ([Reads](../../src/FmcgDms.Api/Persistence/App02c2Reads.cs), [Commands](../../src/FmcgDms.Api/Persistence/App02c2Commands.cs)); allocation và các lane B cũng cần kiểm tra trực tiếp.

Đề xuất 01B: trạng thái **RECEIVE_READY** tường minh, phạm vi tenant/SKU/kho, tham chiếu đúng master hiện hữu và có audit của người có quyền. Đây là kích hoạt riêng cho nhận hàng, không phải mở bán. Ưu tiên metadata/profile tối thiểu, không tạo master song song. Nếu chưa có sale/stock eligibility fence đầy đủ, giữ IsActive=0 cho các lane cũ; UI biểu thị Sẵn sàng nhập / Chưa mở bán. Chỉ endpoint nhận hàng chuyên biệt hiểu RECEIVE_READY; kiểm server-side và regression direct request trên các lane khác. Nếu chọn dùng IsActive=1 thay thế thì phải chứng minh tất cả reader/writer liên quan có điều kiện đủ riêng trước khi bật; không chọn đường đó chỉ vì ít dòng code.

Chốt base UoM/step và lot profile rõ ràng; đề xuất 01A/01B chỉ nhận theo base UoM của profile lô đã hỗ trợ, không tự suy profile từ tên SKU hoặc tạo hạn dùng giả. Mở non-lot khi contract của profile đó có kiểm chứng riêng. Cặp mới cần explicit zero opening có nguồn/audit và balance 0/0; không coi thiếu row là zero, không tự reset existing opening/balance/pool. Chỉ tạo pool khả dụng nếu đúng eligibility của lane, chưa đủ quyền cấp A/B thì không cấp right hoặc quảng cáo available để bán. Không xác nhận cutover thật từ zero opening synthetic.

## 4. UI và API

Menu Kho → Nhập hàng; lịch sử phiếu + chi tiết nguồn, form compact theo shared controls/Light/Dark, không tạo shell mới.

Header: mã chứng từ nguồn DEV duy nhất theo tenant, ngày nghiệp vụ từ server clock (không backdate), kho, ghi chú tùy chọn, xác nhận thực nhận chưa tích mặc định. Dòng: STT, SKU, base UoM read-only, số lượng, lô, hạn dùng, đơn giá vốn VND, thành tiền. Tổng giá trị nhập server tính lại; phân biệt giá vốn nhập với giá bán/VAT. Một SKU có nhiều lô; khóa trùng dòng/định danh lô rõ ràng, giữ thứ tự dòng. Form chưa ghi chỉ là buffer UI, không phải durable draft; chỉ pending command đã gửi được phục hồi. Không offline write.

API đề xuất trong APP-03 synthetic only: GET /api/synthetic/app03/goods-receipts/catalog (eligible pairs, unit/step/lot profile, server clock), GET /goods-receipts và /goods-receipts/{id}, POST /goods-receipts/post, GET /goods-receipts/commands/{commandId}. GET no-store, warehouse claim + current SQL grant, identity/tenant/connection bind server-side. 01B thêm hành động readiness với current grant, ownership, version/eligibility checks. Không tin TenantId, ActorId, total, ngày, trạng thái hay permission từ client. Danh sách lịch sử và tồn đọc từ SQL, có source ID/asOf; không dùng localStorage làm nguồn.

## 5. Ghi nhận atomic, source và lượng/giá trị

Đề xuất một BusinessCommand namespace riêng, payload hash có version và scope actor/tenant; cùng ID cùng payload trả kết quả cũ; khác payload conflict xác định, không xử lý như UNKNOWN. SourceNumber là mã chứng từ nguồn DEV chuẩn hóa theo tenant, kiểm trùng nguồn kể cả command ID/actor khác; unique constraint và transaction. SourceKind mới (đề xuất GOODS_RECEIPT), header source không gắn Customer/Trip giả. Detail bất biến, mỗi dòng source có SKU, location, quantity, amount và lot/expiry, snapshot UoM/step, đơn giá; metadata nguồn nhập và lineage nhỏ nhất để chứng minh xuất xứ. Chỉ thêm schema cần thiết, FK cùng tenant, không tái tạo danh mục. Dùng LedgerEffect PHYSICAL_STOCK dương quantity/value, đúng source line và effect key; không ghi SALES/AR/COGS/CASH/credit/advance, không tạo SaleDelivery hay D4 posting giả. Phân biệt effect ledger với bảng balance, không tính hai lần.

Transaction Dapper SERIALIZABLE: xác minh role, khóa APP01A:STOCK-ALLOC theo thứ tự SKU trước command/source, sau đó khóa DEVF03 reserve và kiểm readiness trong transaction; tái đọc active/profile/stock/lot và business clock trong lock. Validate toàn bộ dòng trước khi mutate; nguồn/line/receipt metadata, effect, physical balance, inbound lot facts và pool thích hợp cùng COMMIT hoặc ROLLBACK. Không tăng AllocatedBaseQuantity, StockRight, giữ/quota do nhập. Với cặp APP-03 đủ điều kiện allocation, tăng OnHandBaseQuantity của StockPool đúng inbound, bảo toàn allocation hiện có; với receive-only, ghi custody đúng nhưng không cấp pool khả dụng trái readiness. Không áp cách này vào slice APP-01A/B lịch sử.

Lot: reuse F03Lot identity theo tenant/SKU/code; cùng lô chỉ nhận thêm nếu expiry khớp, không sửa expiry; reject lô hết hạn theo clock trong lane hàng đạt để bán/nhập, không mở quarantine mới ở đây. Inbound fact append-only source-bound; gộp opening + inbound theo lot/location trước các phép trừ/plus hold/load/release để cả lô mới không có F03LotOpening và receipt bổ sung cùng lô đều được FEFO/owner report nhận đúng một lần. Đối chiếu C3/F03/F05/APP-03/APP-05 readers, không chỉ sửa một báo cáo. Không rewrite opening, lot trail hoặc expected oracle cũ.

Quantity decimal(18,3), value decimal(19,4) theo schema; validate step, >0, precision/overflow và policy cost. Chỉ số tiền VND synthetic đã xác nhận, chưa có chiết khấu/thuế/phí; đề xuất 01A đơn giá VND nguyên dương, chỉ nhận dòng có tích qty × price đúng số VND theo quy tắc scope này, reject số không biểu diễn chính xác thay vì tự thêm policy rounding. Bên xuất tiếp tục cost rounding theo contract hiện có.
- Q1 = Q0 + receivedQty; V1 = V0 + receivedCost; avg = V1/Q1 (khi Q1>0).
- Giữ Q/V chính xác; không persist average đã làm tròn làm nguồn tính tiếp.
- Ví dụ oracle mới độc lập: 10 EA/100.000 VND + 5 EA × 16.000 VND = 15 EA/180.000 VND, avg 12.000 VND. Chuyển 2 EA với cost 24.000 sang xe: kho 13/156.000, xe 2/24.000; không COGS/AR khi chuyển. Đây là expected synthetic, không phải actual.

Không sửa/xóa phiếu đã ghi; sai chứng từ cần correction có nguồn, nằm ngoài increment. Không nhập hàng thực ngoài DEV, không backdate vào kỳ khóa, không tạo supplier/AP, purchase order, thanh toán, VAT/invoice hoặc approval threshold chưa được chốt.

## 6. Kiểm chứng tối thiểu nhưng có giá trị

| Ca | Expected độc lập |
| --- | --- |
| GR-01 Receipt | Header/line/source/effect khớp số lượng, giá trị, kho/SKU/lô; 1 phiếu nhiều dòng, cân Q/V, opening không đổi; owner lot/stock report khớp. |
| GR-02 Tồn dùng được | Nhập bổ sung lô cũ cùng expiry và lô mới không có opening; FEFO, pool và physical balance đúng; giữ/quota hiện hữu không đổi; thử Reserve/Load A trên cặp được phép, cost và lượng đúng; không mở unsupported B. |
| GR-03 Negative | Thiếu grant/thu hồi, peer tenant, inactive/vehicle/quarantine, không đủ readiness, UoM/step/expiry sai, amount overflow, trùng nguồn khác actor, same-ID different payload; không mutation. |
| GR-04 Atomicity | Dòng 2 invalid hoặc inject rollback sau ghi dòng/effect; không để header/line/stock/lot/pool dở dang; retry same ID hợp lệ chỉ một hiệu ứng. |
| GR-05 Concurrency | Hai receipt cùng resource; receipt cạnh Reserve/Load theo lock thực; Q/V, pool, allocation và lot trail bảo toàn, không lost update. |
| GR-06 Recovery | Bỏ ACK sau COMMIT thật, lookup/replay đúng ID, conflict không được hiển thị APPLIED của payload khác; Stop/Resume cùng RunId, credential mới vẫn thấy đúng nguồn. |
| GR-07 Upgrade / 01B | Upgrade DB của phiên đã dùng SKU/Customer/Warehouse: không drop/reset/seed trùng; explicit zero opening cặp mới, lần nhập đầu từ 0, lần sau không tạo opening lần nữa; receipt-only không tự mở bán/Reserve/Quota. |

Dùng verifier scratch riêng, hai tenant, actual SQL độc lập + browser/API thật; giữ source/run/attempt, expected/actual/diff, command/source IDs, digest opening và peer, ledger không liên quan. Giữ nguyên các suites và required Full CI, không tăng timeout/retry mù, không tạo thêm gate vận hành. Xác nhận migration guarded upgrade theo cơ chế APP-03 hiện hành, không chạy verifier lên phiên Owner. Owner chỉ cần dùng chức năng mới (nhập, tìm phiếu/tồn, Stop/Resume); không yêu cầu lặp lại nghiệm thu các danh mục đã chốt nếu không đổi behavior.

## 7. Bàn giao

Bước code tiếp theo đề xuất: **01A** một PR implementation API/SQL/UI + evidence, tiếp ngay 01B để dùng danh mục mới. Trước implementation đối chiếu main CI sau merge #217 (lượt tự động, không mở vòng kiểm chứng mới), đọc AGENTS, giữ business/ và business.lock.json nguyên byte. Cập nhật tài liệu này trong PR thực chất, không tạo chuỗi merge acknowledgement. 01A candidate bổ sung migration, API, UI và ca lifecycle mới; không claim DEV_VERIFIED/production.

## 8. 01A implementation candidate

- Migration 202611300001; receipt metadata and inbound-lot basis append-only; no opening rewrites. Guarded APP-03 profiles only. Payload hash V1 encodes nullable UTF-8 fields separately and binds actor/tenant; recovery requires the original hash. Source number is unique across actors. Base-UoM strings and VND integers are validated server-side.
- Lifecycle evidence runs after existing APP-03.2 day-two oracle, with two lines (old/new lot), independent stock and ledger reads, invalid second line, replay/conflict, inactive masters, actor/tenant denial, and Stop/Resume. Required suites remain intact.
- Main baseline 6e4aa8d5: automatic run 46394067978 had distribution/D.1 failure; not reclassified or rerun. No local Windows/LocalDB/.NET build available in implementation environment; hosted CI and independent review required. Full GR-02 Reserve/Load and owner report, GR-04 injected failure, GR-05 concurrency, and real browser lost-ACK remain acceptance gaps until evidenced. Do not merge as complete while these are missing.

## 9. Independent review — F219-01..05

- F219-01 (P1): core_sql run 46399948062 failed four migration history regressions. Preserve the exact historical predecessor sequence and explicitly assert the new independent receipt sidecar, including missing sidecar, skipped prerequisite, unknown version, ownership and complete-schema negatives. No existing migration or schema guard is relaxed.
- F219-02 (P2): receipt UI must not accept inconsistent HTTP/body terminal responses during lookup. Stored rejections map to HTTP 200; payload conflict remains 409. Keep the original pending request on mismatch.
- F219-03 (P1 acceptance gap): add controlled SQL second-line rollback, same-ID retry/replay and simultaneous two-actor receipt submissions on the same existing lot, with independent Q/V, pool, lot-basis and peer checks. These are source candidates, not evidence of a successful hosted execution. The initial gaps (receipt vs Reserve/Load, actual FEFO/Reserve/Load and owner report, browser lost-ACK) have additional verifier source below; hosted execution is still outstanding. Do not claim DEV_VERIFIED or merge as complete until these are evidenced.

### Review follow-up

- F219-04 (P1 concurrency order): acquire the shared APP01A stock allocation locks (sorted SKU keys) before any receipt command lookup or write. APP-05 Reserve already acquires these locks before accessing BusinessCommand. Keep the existing lot lock before the physical/pool reads; do not change legacy isolation, retry or other command contracts.
- Correct the verifier-only CS4007 compiler failure observed on commit 8523cd32: await the rollback snapshot before comparing arrays. Retain that failed CI attempt.
- Extend the existing scratch lifecycle after the original day-two oracle: issue paired receipt/Reserve and receipt/Load HTTP requests on the same warehouse/SKU, verify FEFO on the new lot and exact moving-average transfer with independent SQL, plus Owner report quantity/value/lot sources. The paired submissions do not guarantee an observed SQL wait; do not label them deterministic contention proof.
- Browser verification now uses a real committed receipt response dropped after the original POST, reload, one deliberately inconsistent HTTP envelope (pending retained), and the genuine payload-bound GET result. Check one source/effect and Q/V independently in SQL. No retry of the browser test or original business command. Browser/SQL results remain hosted-pending.

- F219-05 (P1 upgrade/evidence): legacy APP-03.1a Resume must apply the guarded additive profile migration after verifying both owned tenant databases and the unchanged manifest clock, without reseeding. Preserve the before/after rollback snapshots and serialize named fields for SQL tuple results so raw JSON actually exposes lot quantities, costs, pool allocations and vehicle Q/V. Historical legacy Resume still needs execution evidence; the current lifecycle uses the business-day seed.

### Independent final-HEAD review of a541874e (run 46405452150, attempt 1)

- Core SQL raw TRX 606/606 passed, including all five migration-sidecar tests; APP-02A.4 raw receipts: 24 groups, 60 checkpoints, 1,440/1,440 matching cells and 24/24 unchanged peer digests. Classification FULL; workflow checkout 09a1de713099ffa6624d28640196113dcadf6dae, source a541874ef7df6d6ef7382b3981f85850cea4e58f, base 6e4aa8d5ecb55233a919b068899868c7a48c23ec. APP-03.1a raw SQL verifies 28/28 migration versions in both tenants, original delivery/visit/return/peer comparisons and 1/1 Chromium test. Raw ZIP SHA-256 and CRC checked for artifacts 15372541159, 15371419143, 15373175070, 15371234985 (216 entries).
- F219-06 (P1 verifier regression): APP-03.2 stopped after Reserve at F03LotView.Quantity deserialization (JSON string). The deliberate SQL 51291 rollback occurred before the later failure; no complete receipt artifact was emitted. Add AllowReadingFromString to both F03LotView.Quantity and C3RightView.EligibleWarehouseHeld while retaining WriteAsString (unchanged API response contract). Compare real C3 rights projection against independent held-lot SQL; add focused round-trip test. No timeout/retry or business rule change.
- F219-07 (P1 evidence gap): checkpoint raw receipt SQL per verified stage, before subsequent stages can fail, with explicit source/run/attempt and CHECKPOINT_VERIFIED (not lifecycle PASS). Preserve the original final session-review contract. Make browser interception exact and explicitly assert the inconsistent envelope was injected, not just an existing UNKNOWN label. Chromium lost-ACK and complete receipt SQL remain NOT_VERIFIED until new HEAD execution.

## 10. 01B implementation candidate (Owner instruction 30/11/2026)

- 01A merged in PR #219 at `f9ee98ba6131096ffa23c196511e5fbd8694654a`, source `6903f6b5`. PR Full CI verified at run 46411121210 attempt 2. Automatic main 46428052440 core_sql failed at LocalDB bootstrap before restore/build/test; preserve the failure, no main PASS inferred or reliability remediation claimed.
- Implement receive-only readiness for **both** masters created by the DEV catalog commands, inactive SKU and inactive warehouse, using the existing masters and an immutable pair-level metadata row. No active/inactive flags changed. Mixed existing/new master combinations and non-lot are outside this first scope. Explicit base UoM, operator-entered positive step and mandatory lot/expiry; consistent step across ready pairs for the SKU. Version fence on warehouse and exact current base UoM. Warehouse code becomes read-only once a readiness exists.
- Guarded additive migration 202611300002, independent of the historical APP-03 profile order but requires 01A. The C1 payload-bound command and explicit empty check, immutable zero opening, balance and readiness metadata commit together. Readiness identity is the opening source code; audit binds actor/command. No StockPool, F03Unit, StockRight or commercial policy for receive-only. Inbound post remains the original payload-bound source/ledger transaction; only allocation-capable 01A pairs update a pool. Receipt catalog and stock explicitly distinguish receive-only. Use exact-command replay for lost readiness ACK (not a bare command-id lookup).
- Local environment has no Windows/LocalDB/.NET SDK and Git DNS unavailable. Hosted compilation, Full CI, independent review and GR-07 execution pending; no DEV_VERIFIED/production claim. No new service or business baseline changes.

- GR-07 source verifier now extends the existing APP-03.2 nonce-owned lifecycle without changing the original day-two or 01A expected values. Real browser prepares the existing self-created masters, drops the committed readiness ACK and replays the exact original command, then posts 2.5 × 12,000 VND. Independent SQL asserts one audited zero opening, inactive masters, zero pool/rights/sale units, one physical effect and lot quantity. A second 1.5 × 16,000 receipt expects 4 / 54,000; duplicate preparation, stale/peer/revoked commands, invalid step and direct Sales draft are negative cases. Same-run Resume checks the exact source, lot and Q/V. Schema-history regression tests verify the 01A-only state may upgrade but cannot start runtime until both sidecars exist. Hosted execution, direct Reserve/Quota with otherwise eligible lane resources, and a real predecessor binary session upgrade still need confirmation before complete acceptance.

### 01B independent review — evidence completion candidate

- F220-01: add real HTTP Reserve/Quota denial against the prepared receive-only warehouse, using a genuine confirmed A order with an unreserved active SKU line and a current prepared trip. Also probe D1 with the exact receive-only pair and with the supported field SKU at the same inactive warehouse; require the specific stock/lot eligibility outcomes, not an arbitrary authorization or missing-reference failure. Preserve independent stock/source/rights/peer digests and the receive-only opening. Emit checkpoint 10. The active SKU A line is intentional: an inactive receive-only SKU cannot legally acquire a confirmed A line, and the existing direct draft negative case verifies that earlier fence. No business writer or oracle is changed.
- Initial source `828dd77660300acb7236672a176c5c782e3eef09`, checkout `0b15daf41d2b3b9e340fa146af4e4f6c6e97b267`, run 46431391331 attempt 1: APP-03 succeeded, raw artifact 15386747831 (329 entries, SHA-256/CRC verified), two browser tests passed; checkpoint 08/09 confirmed immutable 0/0, 2.5/30000 then 4/54000, one readiness command, two effects, zero pool/right/unit, unchanged 16 peer digests. Core SQL artifact 15386520832 (190 entries, SHA-256/CRC verified) TRX 606/607 passed, 0 skipped; controlled REL-75.6B witness failed with SQL 1205 in controlled-rollback before original oracle checkpoint (24/24 captured cells, APPLIED/ACKED later, one intentional 51220 retry, XE PARTIAL with one unprojected report). Do not infer a receipt-related runtime regression or suppress the failure. Full CI FAILED.
- New checkpoint 10 requires hosted execution on final HEAD; the actual prior-binary 01A session upgrade remains an explicit GR-07 evidence gap. Do not claim full acceptance or merge readiness until it is closed and final Full CI is verified.
