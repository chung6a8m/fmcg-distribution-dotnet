import { useEffect, useRef, useState, type FormEvent } from 'react'
import { Button } from '../ui/controls'
import { forgetPending, pendingJson, rememberPending, requestSalesApi, type Identity } from '../sales/customer-api'

const api = '/api/synthetic/app03/b-address'
type Trip = { tripId: string; label: string; canSell?: boolean }
type Option = { customerId: string; customerLabel: string; selectionId: string; outletId: string | null;
  addressLabel: string; origin: 'DIRECT' | 'REGISTERED'; registeredRevision: number | null }
type Bound = { commandId: string; shipToSnapshotId: string; customerId: string; customerLabel: string;
  selectionId: string; addressLabel: string }
type Catalog = { tenantId: string; actorId: string; sessionId: string; tripId: string; available: Option[]; bound: Bound[] }
type Pending = { commandId: string; tripId: string; body: string }
type Outcome = { httpStatus: number; code: string; id: string | null; replayed?: boolean }
const guid = /^[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12}$/i

function recover(key: string): Pending | null {
  try {
    const raw = pendingJson(key)
    if (!raw) return null
    const saved = JSON.parse(raw) as Pending
    const body = JSON.parse(saved.body) as Record<string, unknown>
    return guid.test(saved.commandId) && guid.test(saved.tripId) &&
      body.commandId === saved.commandId && body.tripId === saved.tripId &&
      guid.test(String(body.customerId ?? '')) && guid.test(String(body.selectionId ?? '')) &&
      (body.outletId === null || guid.test(String(body.outletId ?? ''))) &&
      Object.keys(body).sort().join(',') === 'commandId,customerId,outletId,selectionId,tripId'
      ? saved : null
  } catch { return null }
}
export function OwnerBAddressBinding({ token, identity, offline }: {
  token: string; identity: Identity; offline: boolean
}) {
  const key = 'app03.b-address.pending.v1.' +
    JSON.stringify([identity.sessionId, identity.tenantId, identity.actorId])
  const [trips, setTrips] = useState<Trip[]>([])
  const [tripId, setTripId] = useState('')
  const [catalog, setCatalog] = useState<Catalog | null>(null)
  const [selectionId, setSelectionId] = useState('')
  const [confirmed, setConfirmed] = useState(false)
  const [pending, setPending] = useState<Pending | null>(() => recover(key))
  const [notice, setNotice] = useState('')
  const [busy, setBusy] = useState(false)
  const inFlight = useRef(false)
  const selected = catalog?.available.find(item => item.selectionId === selectionId)
  const blocked = offline || busy || pending !== null

  async function read<T>(path: string): Promise<T> {
    const response = await requestSalesApi(api, token, path)
    if (!response.ok) throw new Error('Scoped read failed: ' + response.status)
    return await response.json() as T
  }
  async function loadTrip(id: string) {
    const data = await read<Catalog>('/trips/' + id)
    if (data.tripId !== id || data.tenantId !== identity.tenantId ||
        data.actorId !== identity.actorId || data.sessionId !== identity.sessionId)
      throw new Error('Trip or actor identity changed')
    setCatalog(data)
    setSelectionId('')
    setConfirmed(false)
  }
  async function refresh(preferred = tripId) {
    const available = (await read<Trip[]>('/trips')).filter(row => row.canSell === true)
    const first = available.find(item => item.tripId === preferred)?.tripId ?? available[0]?.tripId ?? ''
    setTrips(available); setTripId(first)
    if (first) await loadTrip(first)
    else { setCatalog(null); setSelectionId(''); setConfirmed(false) }
  }
  useEffect(() => {
    let alive = true
    if (offline) { setCatalog(null); setTrips([]); return }
    void (async () => {
      try {
        const rows = (await read<Trip[]>('/trips')).filter(row => row.canSell === true)
        if (!alive) return
        const first = rows.find(row => row.tripId === pending?.tripId)?.tripId ?? rows[0]?.tripId ?? ''
        setTrips(rows); setTripId(first)
        if (first) {
          const data = await read<Catalog>('/trips/' + first)
          if (!alive) return
          if (data.tripId !== first || data.tenantId !== identity.tenantId ||
            data.actorId !== identity.actorId || data.sessionId !== identity.sessionId) throw new Error('Identity drift')
          setCatalog(data)
        }
      } catch { if (alive) setNotice('Không đọc được chuyến và địa chỉ thuộc quyền hiện hành.') }
    })()
    return () => { alive = false }
    // Reinitialize on the signed session identity, not after each local field update.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [token, key, offline])

  async function work(action: () => Promise<void>) {
    if (offline || !navigator.onLine || inFlight.current) return
    inFlight.current = true; setBusy(true); setNotice('')
    try { await action() }
    catch { setNotice('Kết quả hoặc quyền chưa rõ. Giữ nguyên yêu cầu gốc, kiểm tra quyền và kết nối.') }
    finally { inFlight.current = false; setBusy(false) }
  }

  function resolve(original: Pending, lookup: boolean) {
    void work(async () => {
      const path = lookup ? '/trips/' + original.tripId + '/commands/' + original.commandId : '/bind'
      const response = await requestSalesApi(api, token, path, lookup ? undefined : original.body)
      if (lookup && response.status === 404) {
        setNotice('Chưa tìm thấy lệnh gốc ở chuyến này. Chỉ được gửi lại cùng mã và nội dung.')
        return
      }
      const result = await response.json() as Outcome
      if (response.status === 409 && result.code === 'COMMAND_PAYLOAD_CONFLICT') {
        setNotice('Mã lệnh đã thuộc nội dung khác. Giữ nguyên hồ sơ để đối soát.')
        return
      }
      if (response.status === 200 && result.httpStatus === 200 && result.code === 'APPLIED' &&
          result.id && guid.test(result.id)) {
        forgetPending(key, original.commandId); setPending(null)
        try { await refresh(original.tripId); setNotice('Đã gắn địa chỉ bất biến. Snapshot: ' + result.id) }
        catch { setCatalog(null); setNotice('Lệnh đã áp dụng. Cần tải lại trước khi thao tác khác. Snapshot: ' + result.id) }
      } else if (!lookup && [400, 404, 409].includes(response.status) &&
          result.httpStatus === response.status && typeof result.code === 'string' && result.code.length > 0) {
        forgetPending(key, original.commandId); setPending(null)
        setNotice('Không gắn địa chỉ: ' + result.code + '. Kiểm tra dữ liệu và chọn lại.')
      } else {
        setNotice('Không rõ kết quả lệnh gốc. Không tạo lệnh mới.')
      }
    })
  }
  function bind(event: FormEvent) {
    event.preventDefault()
    if (blocked || !confirmed || !selected || !tripId || !catalog || inFlight.current ||
        !trips.some(row => row.tripId === tripId && row.canSell)) return
    const commandId = crypto.randomUUID()
    const original: Pending = {
      commandId, tripId,
      body: JSON.stringify({ commandId, tripId, customerId: selected.customerId,
        selectionId: selected.selectionId, outletId: selected.outletId })
    }
    rememberPending(key, original); setPending(original); setConfirmed(false)
    resolve(original, false)
  }

  return <section className="panel panel-content" aria-labelledby="w1-title">
    <h2 id="w1-title">Gắn địa chỉ giao B — kiểm chứng DEV</h2>
    <p>Chỉ tạo liên kết C1 → D2 cho người được phân công chuyến. Không bán B, ghi tiền hoặc tự xác nhận thanh toán.</p>
    <div className="button-row"><a className="button button-secondary" href="/work/customers">Tạo/chọn địa chỉ C1 gốc</a>
      <Button disabled={blocked} onClick={() => void work(() => refresh())}>Tải lại địa chỉ theo chuyến</Button>
    </div>
    {pending && <section aria-label="Khôi phục lệnh gắn địa chỉ" className="panel panel-content">
      <p>Lệnh gốc: {pending.commandId} · Chuyến: {pending.tripId}</p>
      <div className="button-row">
        <Button disabled={offline || busy} onClick={() => resolve(pending, true)}>Tra cứu lệnh gốc</Button>
        <Button disabled={offline || busy} onClick={() => resolve(pending, false)}>Gửi lại chính xác lệnh gốc</Button>
      </div>
    </section>}
    {offline && <p role="status">Ngoại tuyến. Không thể gắn địa chỉ hoặc gửi lệnh.</p>}
    {notice && <p role="status">{notice}</p>}
    {!offline && <><div className="field">
      <label htmlFor="w1-trip">Chuyến giao B đang được phân công</label>
      <select id="w1-trip" value={tripId} disabled={blocked} onChange={event => {
        const next = event.currentTarget.value
        setTripId(next); setCatalog(null); setConfirmed(false)
        void work(() => loadTrip(next))
      }}>
        {trips.length === 0 && <option value="">Chưa có chuyến hiện hành</option>}
        {trips.map(row => <option key={row.tripId} value={row.tripId}>{row.label}</option>)}
      </select>
    </div>
    {catalog && <><form onSubmit={bind}>
      <div className="field">
        <label htmlFor="w1-selection">Khách hàng và địa chỉ đã chọn tại C1</label>
        <select id="w1-selection" value={selectionId} disabled={blocked} onChange={event => {
          setSelectionId(event.currentTarget.value); setConfirmed(false)
        }}>
          <option value="">Chọn địa chỉ gốc hợp lệ</option>
          {catalog.available.map(row =>
            <option key={row.selectionId} value={row.selectionId}>
              {row.customerLabel} · {row.addressLabel} · {row.origin === 'REGISTERED' ? 'v' + row.registeredRevision : 'Một lần'}
            </option>)}
        </select>
      </div>
      {!catalog.available.length && <p>Không có địa chỉ chưa gắn nào của người thực hiện. Hãy chọn địa chỉ gốc ở màn Khách hàng.</p>}
      {selected && <p>Selection: {selected.selectionId} · {selected.origin === 'REGISTERED' ? 'Phiên bản ' + selected.registeredRevision : 'Trực tiếp'}</p>}
      <label><input type="checkbox" checked={confirmed} disabled={blocked || !selected}
        onChange={event => setConfirmed(event.currentTarget.checked)} />
        Tôi đã kiểm tra khách hàng, chuyến và địa chỉ gốc.</label>
      <div className="button-row"><Button type="submit" variant="primary" disabled={blocked || !confirmed || !selected}>
        Gắn địa chỉ D2 cho chuyến
      </Button></div>
    </form>
    <h3>Địa chỉ đã gắn (bất biến trong chuyến)</h3>
    {!catalog.bound.length ? <p>Chưa có địa chỉ đã gắn của người thực hiện trong chuyến này.</p> :
      <ul>{catalog.bound.map(row => <li key={row.commandId}>
        {row.customerLabel} · {row.addressLabel}
        <p>Snapshot {row.shipToSnapshotId} · Lệnh {row.commandId}</p>
      </li>)}</ul>}
    </>}</>}
  </section>
}
