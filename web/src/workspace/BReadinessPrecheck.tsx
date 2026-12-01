import { useEffect, useState } from 'react'
import { Button } from '../ui/controls'
import { requestSalesApi } from '../sales/customer-api'

const api = '/api/synthetic/app02c3'
type Warehouse = { warehouseId: string; warehouseCode: string }
type Trip = { id: string; code: string }
type Lot = { lotId: string; code: string; expiresOn: string; freeQuantity: string; eligibleQuantity: string }
type Pair = {
  readinessId: string; transitionId: string | null; skuId: string; skuCode: string; skuName: string
  baseUom: string; step: string; quantity: string | null; value: string | null
  poolQuantity: string | null; allocated: string | null; poolFree: string | null; eligibleFree: string | null
  vehicleOpening: string; status: string; reasons: string[]; lots: Lot[]
}
type Catalog = {
  businessDate: string; asOf: string; warehouseId: string; tripId: string | null; vehicleId: string | null
  tripState: string; bWriteEnabled: false; pairs: Pair[]
}

const reasons: Record<string, string> = {
  COMMITTED_PAIR_REQUIRED: 'Chưa có nguồn chuẩn bị tồn A đã commit.',
  BASE_EA_STEP_ONE_REQUIRED: 'Chỉ kiểm tra SKU EA, bước 1, không quy đổi.',
  GIFT_UNSUPPORTED: 'Chưa hỗ trợ hàng quà tặng.',
  PHYSICAL_FACTS_MISSING: 'Thiếu dữ liệu tồn vật lý.',
  PHYSICAL_FACTS_INVALID: 'Số lượng/giá trị tồn không phù hợp.',
  POOL_FACTS_MISSING: 'Chưa có pool phân bổ.',
  POOL_FACTS_INVALID: 'Pool và tồn vật lý chưa khớp.',
  LOT_RIGHT_SOURCE_INVALID: 'Nguồn quyền giữ lô không hợp lệ.',
  LOT_FACTS_MISSING: 'Chưa có số liệu lô đã chuẩn bị.',
  LOT_POOL_MISMATCH: 'Số lượng lô và pool chưa khớp.',
  NO_ELIGIBLE_LOT: 'Không có lô tự do còn hạn đủ điều kiện.',
  TRIP_NOT_SELECTED: 'Chưa chọn chuyến.',
  TRIP_NOT_PREPARED: 'Chuyến/xe không còn đủ điều kiện.',
  TRIP_DAY_MISMATCH: 'Chuyến không thuộc ngày nghiệp vụ hiện hành.',
  VEHICLE_OPENING_REQUIRED: 'Xe chưa có số dư mở đầu cho SKU.',
  VEHICLE_OPENING_INCONSISTENT: 'Số dư mở đầu và tồn xe không nhất quán.',
}
const show = (v: string | null) => v ?? 'Chưa rõ'

export function BReadinessPrecheck({ token, offline, warehouses, refresh }: {
  token: string; offline: boolean; warehouses: Warehouse[]; refresh: number
}) {
  const [warehouse, setWarehouse] = useState('')
  const [trip, setTrip] = useState('')
  const [trips, setTrips] = useState<Trip[]>([])
  const [result, setResult] = useState<Catalog | null>(null)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState('')
  // Cancel display of a stale response when identity, connectivity, or receipt snapshot changes.
  const [requested, setRequested] = useState<{ warehouse: string; trip: string; nonce: number } | null>(null)
  useEffect(() => {
    setResult(null); setRequested(null); setError('')
    setTrips([]); setTrip(''); setBusy(false); setTripRequest(0)
  }, [token, offline, refresh])
  useEffect(() => {
    if (!requested || offline) return
    let current = true
    const query = new URLSearchParams({ warehouseId: requested.warehouse })
    if (requested.trip) query.set('tripId', requested.trip)
    setBusy(true); setResult(null); setError('')
    void (async () => {
      try {
        const response = await requestSalesApi(api, token, '/b-readiness?' + query.toString())
        if (!response.ok) throw new Error('Read rejected')
        const data = await response.json() as Catalog
        if (data.warehouseId !== requested.warehouse || (data.tripId ?? '') !== requested.trip || data.bWriteEnabled !== false)
          throw new Error('Unexpected B readiness scope')
        if (current) setResult(data)
      } catch {
        if (current) setError('Không tải được kiểm tra B theo quyền hiện hành. Hãy kiểm tra lại phạm vi.')
      } finally { if (current) setBusy(false) }
    })()
    return () => { current = false }
  }, [requested, offline, token, refresh])

  // Explicit read, no automatic calls added to the existing receipt workflow.
  const [tripRequest, setTripRequest] = useState(0)
  useEffect(() => {
    if (!tripRequest || offline) return
    let current = true
    setBusy(true)
    void (async () => {
      try {
        const response = await requestSalesApi(api, token, '/trips')
        if (!response.ok) throw new Error('Trip read rejected')
        const data = await response.json() as Trip[]
        if (current) { setTrips(data); setTrip(''); setResult(null); setError('') }
      } catch {
        if (current) { setTrips([]); setTrip(''); setResult(null); setError('Không tải được chuyến hiện hành.') }
      } finally { if (current) setBusy(false) }
    })()
    return () => { current = false }
  }, [tripRequest, offline, token, refresh])

  const options = [...new Map(warehouses.map(w => [w.warehouseId, w.warehouseCode]))]
  const disabled = busy || offline
  return <section className="panel panel-content" aria-labelledby="b-readiness-title">
    <h3 id="b-readiness-title">Kiểm tra chuẩn bị bán B</h3>
    <p>Chỉ đọc số liệu SQL. Chưa cấp quota, chưa nạp và chưa mở bán B cho SKU có lô.</p>
    <label className="field">Kho kiểm tra B
      <select value={warehouse} disabled={disabled} onChange={e => {
        setWarehouse(e.currentTarget.value); setResult(null); setRequested(null); setError('')
      }}>
        <option value="">Chọn kho</option>
        {options.map(([id, code]) => <option key={id} value={id}>{code}</option>)}
      </select>
    </label>
    <Button disabled={disabled} onClick={() => { setResult(null); setRequested(null); setTripRequest(n => n + 1) }}>
      Tải chuyến kiểm tra B
    </Button>
    <label className="field">Chuyến kiểm tra B
      <select value={trip} disabled={disabled} onChange={e => {
        setTrip(e.currentTarget.value); setResult(null); setRequested(null); setError('')
      }}>
        <option value="">Chưa chọn chuyến</option>
        {trips.map(t => <option key={t.id} value={t.id}>{t.code}</option>)}
      </select>
    </label>
    <Button disabled={disabled || !options.some(([id]) => id === warehouse)} onClick={() =>
      setRequested({ warehouse, trip, nonce: (requested?.nonce ?? 0) + 1 })}>
      Kiểm tra chuẩn bị bán B
    </Button>
    {busy && !offline && <p role="status">Đang kiểm tra B từ SQL.</p>}
    {offline && <p role="status">Cần kết nối để kiểm tra B.</p>}
    {error && !offline && <p role="alert">{error}</p>}
    {!offline && result && options.some(([id]) => id === result.warehouseId) && <>
      <p>Ngày nghiệp vụ: {result.businessDate.slice(0, 10)} · As of (UTC nghiệp vụ): {result.asOf}</p>
      <p>Kho: {options.find(([id]) => id === result.warehouseId)?.[1]} · Chuyến: {result.tripId ?? 'Chưa chọn'} · Xe: {result.vehicleId ?? 'Chưa rõ'}</p>
      {result.pairs.length === 0 ? <p>Không có cặp kho/SKU tự tạo đã chuẩn bị nhận hàng trong phạm vi này.</p> :
        <div className="app03-table-scroll"><table className="app03-handoff-table" aria-label="Điều kiện chuẩn bị bán B">
          <thead><tr><th>SKU / nguồn</th><th>ĐVT / bước</th><th>Tồn / VND</th><th>Pool / phân bổ / tự do</th><th>FEFO đủ điều kiện</th><th>Xe / kết quả</th></tr></thead>
          <tbody>{result.pairs.map(p => <tr key={p.readinessId}>
            <td data-label="SKU / nguồn">{p.skuCode} · {p.skuName}<p>{p.transitionId ?? p.readinessId}</p></td>
            <td data-label="ĐVT / bước">{p.baseUom} / {p.step}</td>
            <td data-label="Tồn / VND">{show(p.quantity)} / {show(p.value)} VND</td>
            <td data-label="Pool / phân bổ / tự do">{show(p.poolQuantity)} / {show(p.allocated)} / {show(p.poolFree)}</td>
            <td data-label="FEFO đủ điều kiện">{show(p.eligibleFree)} {p.baseUom}
              {p.lots.length > 0 && <ul>{p.lots.map(l => <li key={l.lotId}>
                {l.code} · <time dateTime={l.expiresOn.slice(0, 10)}>{l.expiresOn.slice(0, 10)}</time>
                {' · Tự do ' + l.freeQuantity + ' · Đủ điều kiện ' + l.eligibleQuantity}
              </li>)}</ul>}
            </td>
            <td data-label="Xe / kết quả">{p.vehicleOpening === 'PRESENT' ? 'Có mở đầu' : p.vehicleOpening === 'MISSING'
              ? 'Chưa mở đầu' : p.vehicleOpening === 'NOT_SELECTED' ? 'Chưa chọn xe' : 'Không nhất quán'}
              <p>{p.status === 'PRECHECK_PASSED' ? 'Đạt kiểm tra chỉ đọc / Chưa mở bán B'
                : p.reasons.map(r => reasons[r] ?? r).join(' ')}</p>
            </td>
          </tr>)}</tbody>
        </table></div>}
    </>}
  </section>
}
