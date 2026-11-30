import { useEffect, useState } from 'react'
import { Button } from '../ui/controls'
import { requestSalesApi } from '../sales/customer-api'

const api = '/api/synthetic/app03/goods-receipts'
type Pair = { readinessId: string; warehouseCode: string; skuCode: string; skuName: string; baseUom: string
  step: string; quantity: string | null; value: string | null; receiptLines: number
  status: 'PRECHECK_PASSED' | 'BLOCKED'; reasons: string[] }
type Snapshot = { businessDate: string; asOf: string; pairs: Pair[] }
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
}

export function SalesReadinessPrecheck({ token, offline }: { token: string; offline: boolean }) {
  const [requestId, setRequestId] = useState(0)
  const [result, setResult] = useState<Snapshot | null>(null)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState('')
  useEffect(() => {
    let current = true
    setResult(null); setError(''); setBusy(false)
    if (requestId !== 0 && !offline) {
      setBusy(true)
      void requestSalesApi(api, token, '/sales-readiness').then(async response => {
        if (!response.ok) throw new Error('Precheck unavailable')
        const value = await response.json() as Snapshot
        if (typeof value.businessDate !== 'string' || typeof value.asOf !== 'string' || !Array.isArray(value.pairs)
          || value.pairs.some(p => !Array.isArray(p.reasons) || !['PRECHECK_PASSED', 'BLOCKED'].includes(p.status)
            || (p.status === 'PRECHECK_PASSED') !== (p.reasons.length === 0))) throw new Error('Invalid precheck')
        if (current) setResult(value)
      }).catch(() => { if (current) setError('Không kiểm tra được điều kiện tồn kho. Kiểm tra kết nối và quyền hiện hành.') })
        .finally(() => { if (current) setBusy(false) })
    }
    return () => { current = false }
  }, [requestId, token, offline])

  return <section className="panel panel-content" aria-labelledby="sales-readiness-precheck-title">
    <h3 id="sales-readiness-precheck-title">Kiểm tra chuẩn bị bán A</h3>
    <p>Chỉ đọc điều kiện hàng hóa và nguồn nhập; không kích hoạt danh mục, cấp quyền, tạo giá bán hay quota.</p>
    <Button disabled={offline || busy} onClick={() => {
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
              <td data-label="Kết quả">{p.status === 'PRECHECK_PASSED' ? 'Đạt kiểm tra trước / Chưa mở bán' :
                <>Chưa đạt: {p.reasons.map(code => reasons[code] ?? code).join(' ')}</>}</td>
              <td data-label="Nguồn chuẩn bị">{p.readinessId}</td>
            </tr>)}</tbody>
          </table>
        </div>}
    </>}
  </section>
}
