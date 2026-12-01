import { useEffect, useRef, useState } from 'react'
import { Button } from '../ui/controls'
import { forgetPending, pendingJson, rememberPending, requestSalesApi, type Identity } from '../sales/customer-api'

const api = '/api/synthetic/app03/goods-receipts'
type Pair = { readinessId: string; warehouseId: string; warehouseCode: string; skuId: string; skuCode: string; skuName: string
  baseUom: string; step: string; quantity: string | null; value: string | null; receiptLines: number
  warehouseVersion: string; transitionId: string | null
  status: 'PRECHECK_PASSED' | 'BLOCKED' | 'A_STOCK_READY'; reasons: string[] }
type Snapshot = { businessDate: string; asOf: string; pairs: Pair[] }
type Pending = { commandId: string; readinessId: string; warehouseId: string; skuId: string
  warehouseVersion: string; expectedQuantity: string; expectedValue: string; confirmed: boolean }
const uuid = /^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i
const reasons: Record<string, string> = {
  RECEIVE_PAIR_INVALID: 'Cặp không còn thỏa điều kiện chỉ nhập.',
  READINESS_PROVENANCE_INVALID: 'Nguồn chuẩn bị không hợp lệ.',
  PAIR_NOT_ISOLATED: 'SKU hoặc kho có cặp/tồn/quyền khác.',
  NO_RECEIPT_STOCK: 'Chưa có hàng nhập với số lượng và giá trị dương.',
  Q_V_MISMATCH: 'Tồn vật lý không khớp chứng từ nhập.',
  LOT_MISMATCH: 'Số lượng theo lô không khớp tồn.',
  EXPIRED_LOT: 'Có lô hết hạn theo ngày nghiệp vụ.',
  PROFILE_MISMATCH: 'ĐVT hoặc bước số lượng không khớp.',
  LEDGER_MISMATCH: 'Hiệu ứng sổ kho hoặc nguồn chứng từ không khớp.',
  PROMOTED_PAIR_INVALID: 'Hồ sơ chuyển trạng thái tồn A không còn khớp điều kiện kho/SKU.',
}
const rejected: Record<string, number> = {
  SALES_READY_FIELDS_INVALID: 400, COMMAND_ID_INVALID: 400, SALES_READY_NOT_FOUND: 404,
  SALES_READY_ALREADY_APPLIED: 409, SALES_READY_STALE: 409, SALES_READY_BLOCKED: 409,
  COMMAND_PAYLOAD_CONFLICT: 409,
}
function restore(key: string): Pending | null {
  try {
    const p = JSON.parse(pendingJson(key) ?? 'null') as Pending | null
    return p && [p.commandId, p.readinessId, p.warehouseId, p.skuId].every(id => typeof id === 'string' && uuid.test(id))
      && /^[0-9a-f]{16}$/i.test(p.warehouseVersion) && typeof p.expectedQuantity === 'string'
      && typeof p.expectedValue === 'string' && p.confirmed === true ? p : null
  } catch { return null }
}

export function SalesReadinessPrecheck({ token, identity, offline, disabled, refresh, onApplied, onPendingChange }:
  { token: string; identity: Identity; offline: boolean; disabled: boolean; refresh: number
    onApplied: () => void; onPendingChange: (blocked: boolean) => void }) {
  const key = 'app03.sales-readiness.pending.v1.' + JSON.stringify([identity.sessionId, identity.tenantId, identity.actorId])
  const [pending, setPending] = useState(() => restore(key))
  const [requestId, setRequestId] = useState(0)
  const [result, setResult] = useState<Snapshot | null>(null)
  const [selected, setSelected] = useState('')
  const [confirmed, setConfirmed] = useState(false)
  const [busy, setBusy] = useState(false)
  const [writing, setWriting] = useState(false)
  const [error, setError] = useState('')
  const [message, setMessage] = useState('')
  const inFlight = useRef(false)
  useEffect(() => { onPendingChange(writing || pending !== null) }, [writing, pending, onPendingChange])
  useEffect(() => {
    let current = true
    setResult(null); setError(''); setBusy(false); setSelected(''); setConfirmed(false)
    if (requestId !== 0 && !offline) {
      setBusy(true)
      void requestSalesApi(api, token, '/sales-readiness').then(async response => {
        if (!response.ok) throw new Error('Precheck unavailable')
        const value = await response.json() as Snapshot
        if (typeof value.businessDate !== 'string' || typeof value.asOf !== 'string' || !Array.isArray(value.pairs)
          || value.pairs.some(p => !Array.isArray(p.reasons) || !['PRECHECK_PASSED', 'BLOCKED', 'A_STOCK_READY'].includes(p.status)
            || (p.status !== 'BLOCKED') !== (p.reasons.length === 0)
            || (p.status === 'A_STOCK_READY' && !(typeof p.transitionId === 'string' && uuid.test(p.transitionId)))
            || (p.status === 'PRECHECK_PASSED' && p.transitionId != null)))
          throw new Error('Invalid precheck')
        if (current) setResult(value)
      }).catch(() => { if (current) setError('Không kiểm tra được điều kiện tồn kho. Kiểm tra kết nối và quyền hiện hành.') })
        .finally(() => { if (current) setBusy(false) })
    }
    return () => { current = false }
  }, [requestId, token, offline, refresh])

  async function resolve(command: Pending) {
    if (disabled || offline || !navigator.onLine || inFlight.current) return
    inFlight.current = true; setWriting(true); setError(''); setMessage('')
    try {
      const response = await requestSalesApi(api, token, '/sales-readiness', JSON.stringify(command))
      if (![200, 400, 404, 409].includes(response.status)) throw new Error('Unknown result')
      const outcome = await response.json() as { httpStatus: number; code: string; id: string | null }
      const applied = response.status === 200 && outcome.httpStatus === 200 && outcome.code === 'APPLIED'
        && typeof outcome.id === 'string' && uuid.test(outcome.id)
      const denied = response.status === outcome.httpStatus && rejected[outcome.code] === outcome.httpStatus
        && outcome.id == null
      if (!applied && !denied) throw new Error('Unknown outcome')
      forgetPending(key, command.commandId); setPending(null); setConfirmed(false); setSelected('')
      if (applied) { setMessage('Đã chuẩn bị tồn cho A; vẫn cần chính sách thương mại được duyệt.'); onApplied() }
      else { setMessage('Yêu cầu bị từ chối: ' + outcome.code); setRequestId(n => n + 1) }
    } catch { setMessage('Chưa rõ kết quả chuẩn bị bán A. Chỉ gửi lại đúng yêu cầu gốc để xác nhận.') }
    finally { inFlight.current = false; setWriting(false) }
  }
  const row = result?.pairs.find(p => p.readinessId === selected)
  const blocked = offline || disabled || busy || writing || pending !== null
  function promote() {
    if (blocked || !navigator.onLine || inFlight.current || !confirmed || row?.status !== 'PRECHECK_PASSED'
      || row.quantity == null || row.value == null) return
    const command = { commandId: crypto.randomUUID(), readinessId: row.readinessId, warehouseId: row.warehouseId,
      skuId: row.skuId, warehouseVersion: row.warehouseVersion, expectedQuantity: row.quantity,
      expectedValue: row.value, confirmed: true }
    rememberPending(key, command); setPending(command); void resolve(command)
  }
  return <section className="panel panel-content" aria-labelledby="sales-readiness-precheck-title">
    <h3 id="sales-readiness-precheck-title">Kiểm tra chuẩn bị bán A</h3>
    <p>Chuẩn bị riêng điều kiện hàng hóa cho A. Không tạo giá bán, quyền giữ hàng, quota B hoặc tồn xe.</p>
    <Button disabled={blocked} onClick={() => {
      setResult(null); setRequestId(n => n + 1)
    }}>Kiểm tra chuẩn bị bán A</Button>
    {busy && !offline && <p role="status">Đang kiểm tra dữ liệu SQL.</p>}
    {error && !offline && <p role="alert">{error}</p>}
    {!offline && result && <>
      <p>Ngày nghiệp vụ: {result.businessDate.slice(0, 10)} · Thời điểm SQL: {result.asOf} (UTC)</p>
      {result.pairs.length === 0 ? <p>Chưa có cặp danh mục đã chuẩn bị nhận hàng.</p> :
        <div className="app03-table-scroll">
          <table className="app03-handoff-table" aria-label="Điều kiện chuẩn bị bán A">
            <thead><tr><th>Kho / SKU</th><th>ĐVT / bước</th><th>Tồn / giá trị VND</th><th>Kết quả</th><th>Nguồn chuẩn bị</th></tr></thead>
            <tbody>{result.pairs.map(p => <tr key={p.readinessId}>
              <td data-label="Kho / SKU">{p.warehouseCode} · {p.skuCode} · {p.skuName}</td>
              <td data-label="ĐVT / bước">{p.baseUom} / {p.step}</td>
              <td data-label="Tồn / giá trị">{p.quantity ?? 'Chưa rõ'} / {p.value ?? 'Chưa rõ'} · {p.receiptLines} dòng nhập</td>
              <td data-label="Kết quả">{p.status === 'A_STOCK_READY' ? 'Đã chuẩn bị tồn A / Cần chính sách thương mại' :
                p.status === 'PRECHECK_PASSED' ? <>Đạt kiểm tra trước / Chưa mở bán
                  <Button disabled={blocked} onClick={() => { setSelected(p.readinessId); setConfirmed(false) }}>Chọn chuẩn bị</Button></> :
                  <>Chưa đạt: {p.reasons.map(code => reasons[code] ?? code).join(' ')}</>}</td>
              <td data-label="Nguồn chuẩn bị">{p.transitionId ?? p.readinessId}</td>
            </tr>)}</tbody>
          </table>
        </div>}
      {row?.status === 'PRECHECK_PASSED' && <section aria-label="Xác nhận chuẩn bị tồn A">
        <p>{row.warehouseCode} · {row.skuCode}: {row.quantity} {row.baseUom} / {row.value} VND</p>
        <label><input type="checkbox" checked={confirmed} disabled={blocked}
          onChange={e => setConfirmed(e.currentTarget.checked)} /> Xác nhận chuẩn bị tồn A theo số liệu trên</label>
        <Button disabled={blocked || !confirmed} onClick={promote}>Chuẩn bị tồn A</Button>
      </section>}
    </>}
    {pending && <section aria-label="Khôi phục chuẩn bị bán A">
      <p>Yêu cầu chưa xác nhận: {pending.commandId}</p>
      <Button disabled={offline || disabled || writing} onClick={() => { void resolve(pending) }}>Gửi lại đúng yêu cầu chuẩn bị bán A</Button>
    </section>}
    {message && <p role="status">{message}</p>}
  </section>
}
