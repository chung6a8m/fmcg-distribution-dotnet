import { useEffect, useRef, useState, type FormEvent } from 'react'
import { Button, Field, Notice } from '../ui/controls'
import { forgetPending, pendingJson, rememberPending, requestSalesApi, type Identity } from '../sales/customer-api'

const api = '/api/synthetic/app03/b-lot-warehouse'
const uuid = /^[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}$/i
type Pair = { warehouseId: string; warehouseCode: string; skuId: string; skuCode: string }
type Catalog = Identity & { trips: { id: string; code: string }[]; pairs: Pair[] }
type Right = { right: { id: string; warehouseId: string; warehouseCode: string; skuId: string; skuCode: string
  granted: string; loaded: string; warehouseHeld: string; lots: { code: string; expiresOn: string; quantity: string }[] }
  opening: 'MISSING' | 'PRESENT' | 'INCONSISTENT'; eligibleHeld: string }
type Precheck = { businessDate: string; asOf: string; warehouseId: string; tripId: string
  pairs: { skuId: string; transitionId: string | null; eligibleFree: string | null; vehicleOpening: string; reasons: string[] }[] }
type Kind = 'quota' | 'open' | 'load'
type Pending = { kind: Kind; commandId: string; tripId: string; body: string }
type Outcome = { status: string; outcomeCode: string | null; reasonCode: string | null; sourceId: string | null; replayed: boolean }
const codes: Record<Kind, string> = { quota: 'B_QUOTA_GRANTED', open: 'B_VEHICLE_OPENED', load: 'MANIFEST_LOADED' }
const names: Record<Kind, string> = { quota: 'Cấp quota theo lô', open: 'Mở xe 0/0', load: 'Nạp hàng theo lô' }
const messages: Record<string, string> = {
  B01B_QUOTA_NOT_ELIGIBLE: 'Không đủ hàng theo lô hợp lệ hoặc nguồn tồn chưa nhất quán.',
  B01B_TRIP_WAREHOUSE_OR_EXIT_SCOPE_INVALID: 'Kho hoặc đường trả hàng của chuyến không hợp lệ.',
  B01B_VEHICLE_OPENING_NOT_ELIGIBLE: 'Xe đã có số dư mở đầu hoặc không đủ điều kiện mở.',
  PHYSICAL_OPENING_REQUIRED: 'Cần mở xe tường minh trước khi nạp hàng.',
  C3_STALE_WAREHOUSE_HELD: 'Hàng giữ tại kho đã thay đổi.',
  F03_LOT_STOCK_INSUFFICIENT: 'Lô còn đủ hạn dùng không đáp ứng số lượng yêu cầu.',
}
function restore(key: string): Pending | null {
  try {
    const p = JSON.parse(pendingJson(key) ?? 'null') as Pending | null
    if (!p || !Object.hasOwn(codes, p.kind) || !uuid.test(p.commandId) || !uuid.test(p.tripId)) return null
    const body = JSON.parse(p.body)
    return body.commandId === p.commandId && body.tripId === p.tripId ? p : null
  } catch { return null }
}
function positive(value: string) {
  return /^\d{1,15}$/.test(value) && Number(value) > 0 && Number.isSafeInteger(Number(value))
}
async function read<T>(token: string, path: string, base = api): Promise<T> {
  const response = await requestSalesApi(base, token, path)
  if (!response.ok) throw new Error('HTTP ' + response.status)
  return response.json() as Promise<T>
}
function validOutcome(o: Outcome, http: number, lookup: boolean, kind: Kind) {
  if (o.status === 'APPLIED') {
    return http === 200 && o.outcomeCode === codes[kind] && (kind === 'open' ? o.sourceId == null : uuid.test(o.sourceId ?? ''))
  }
  return o.status === 'REJECTED' && (lookup ? http === 200 : http === 422 || http === 400)
    && o.sourceId == null && typeof o.reasonCode === 'string' && o.reasonCode.length > 0
}
export function OwnerBLotWarehouse({ token, identity, offline }: { token: string; identity: Identity; offline: boolean }) {
  const key = 'app03.b01-owner-warehouse.pending.v1.' + JSON.stringify([identity.sessionId, identity.tenantId, identity.actorId])
  const [catalog, setCatalog] = useState<Catalog | null>(null)
  const [tripId, setTripId] = useState('')
  const [pairKey, setPairKey] = useState('')
  const [rightId, setRightId] = useState('')
  const [rights, setRights] = useState<Right[]>([])
  const [precheck, setPrecheck] = useState<Precheck | null>(null)
  const [quota, setQuota] = useState('')
  const [amount, setAmount] = useState('')
  const [confirmed, setConfirmed] = useState(false)
  const [pending, setPending] = useState(() => restore(key))
  const [notice, setNotice] = useState('')
  const [busy, setBusy] = useState(false)
  const inFlight = useRef(false)
  const pair = catalog?.pairs.find(p => p.warehouseId + ':' + p.skuId === pairKey)
  const selected = rights.find(r => r.right.id === rightId)
  const pre = pair && precheck?.pairs.find(p => p.skuId === pair.skuId)
  const enabled = !offline && !busy && pending === null
  const quotaAllowed = precheck?.tripId === tripId && precheck?.warehouseId === pair?.warehouseId &&
    !!pre?.transitionId && pre.reasons.every(reason => reason === 'VEHICLE_OPENING_REQUIRED') &&
    pre.eligibleFree !== null && Number(pre.eligibleFree) > 0
  const canOpen = !!selected && selected.opening === 'MISSING' && Number(selected.right.loaded) === 0 &&
    Number(selected.right.warehouseHeld) > 0
  const canLoad = !!selected && selected.opening === 'PRESENT' && Number(selected.eligibleHeld) > 0

  async function reload(preferred = tripId) {
    const c = await read<Catalog>(token, '/catalog')
    if (c.tenantId !== identity.tenantId || c.actorId !== identity.actorId || c.sessionId !== identity.sessionId)
      throw new Error('Identity mismatch')
    const trip = c.trips.find(t => t.id === preferred)?.id ?? c.trips[0]?.id ?? ''
    const next = trip ? await read<Right[]>(token, '/trips/' + trip + '/rights') : []
    setCatalog(c); setTripId(trip); setRights(next); setPrecheck(null); setConfirmed(false)
    setPairKey(old => c.pairs.some(p => p.warehouseId + ':' + p.skuId === old) ? old : '')
    setRightId(old => next.some(r => r.right.id === old) ? old : '')
  }
  useEffect(() => {
    let active = true
    if (offline) { setCatalog(null); setRights([]); setPrecheck(null); return }
    if (inFlight.current) return
    inFlight.current = true; setBusy(true)
    void (async () => {
      try {
        const c = await read<Catalog>(token, '/catalog')
        if (c.tenantId !== identity.tenantId || c.actorId !== identity.actorId || c.sessionId !== identity.sessionId)
          throw new Error('Identity mismatch')
        const trip = c.trips.find(t => t.id === pending?.tripId)?.id ?? c.trips[0]?.id ?? ''
        const next = trip ? await read<Right[]>(token, '/trips/' + trip + '/rights') : []
        if (active) { setCatalog(c); setTripId(trip); setRights(next) }
      } catch { if (active) setNotice('Không tải được phạm vi kho hiện hành.') }
      finally { inFlight.current = false; if (active) setBusy(false) }
    })()
    return () => { active = false }
    // identity is the shell's validated stable key. Do not re-send a command.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [token, offline, key])

  async function work(action: () => Promise<void>) {
    if (offline || !navigator.onLine || inFlight.current) return
    inFlight.current = true; setBusy(true); setNotice('')
    try { await action() }
    catch { setNotice('Không xác định được kết quả hoặc quyền đã thay đổi. Kiểm tra dữ liệu trước khi tiếp tục.') }
    finally { inFlight.current = false; setBusy(false) }
  }
  function changeTrip(value: string) {
    setConfirmed(false); setPrecheck(null); setRightId(''); setRights([])
    void work(() => reload(value))
  }
  function check() {
    if (!pair || !tripId || !enabled) return
    const path = '/b-readiness?' + new URLSearchParams({ warehouseId: pair.warehouseId, tripId }).toString()
    void work(async () => {
      const result = await read<Precheck>(token, path, '/api/synthetic/app02c3')
      if (result.tripId !== tripId || result.warehouseId !== pair.warehouseId) throw new Error('Scope mismatch')
      setPrecheck(result)
    })
  }
  function resolve(command: Pending, lookup: boolean) {
    void work(async () => {
      if (!lookup) { rememberPending(key, command); setPending(command) }
      const path = lookup ? '/trips/' + command.tripId + '/' + (command.kind === 'quota' ? 'grants' : 'commands') + '/' + command.commandId
        : '/' + command.kind
      const response = await requestSalesApi(api, token, path, lookup ? undefined : command.body)
      if (lookup && response.status === 404) {
        setNotice('Chưa tìm thấy kết quả gốc. Chỉ gửi lại cùng mã và nội dung nếu cần.')
        return
      }
      const outcome = await response.json() as Outcome
      if (outcome.status === 'CONFLICT') {
        setNotice('Mã yêu cầu đã dùng cho nội dung khác. Giữ nguyên yêu cầu để đối chiếu.')
        return
      }
      if (!validOutcome(outcome, response.status, lookup, command.kind)) throw new Error('Unknown outcome')
      forgetPending(key, command.commandId); setPending(null); setConfirmed(false)
      setQuota(''); setAmount('')
      const text = outcome.status === 'APPLIED' ? names[command.kind] + ' thành công.'
        : messages[outcome.reasonCode ?? ''] ?? 'Yêu cầu bị từ chối · ' + outcome.reasonCode
      try { await reload(command.tripId); setNotice(text) }
      catch { setCatalog(null); setRights([]); setNotice(text + ' Cần tải lại dữ liệu.') }
    })
  }
  function submit(event: FormEvent, kind: Kind) {
    event.preventDefault()
    if (!enabled || !tripId || !catalog?.trips.some(t => t.id === tripId) || inFlight.current) return
    const commandId = crypto.randomUUID()
    const base = { commandId, tripId }
    let body: object
    if (kind === 'quota') {
      if (!pair || !quotaAllowed || !positive(quota) || Number(quota) > Number(pre?.eligibleFree)) return
      body = { ...base, warehouseId: pair.warehouseId, skuId: pair.skuId, quantity: quota }
    } else if (kind === 'open') {
      if (!selected || !canOpen || !confirmed) return
      body = { ...base, rightId: selected.right.id, confirmed: true }
    } else {
      if (!selected || !canLoad || !positive(amount) || Number(amount) > Number(selected.eligibleHeld)) return
      body = { ...base, lines: [{ rightId: selected.right.id, expectedWarehouseHeld: selected.right.warehouseHeld, quantity: amount }] }
    }
    resolve({ kind, commandId, tripId, body: JSON.stringify(body) }, false)
  }

  return <section className="panel panel-content" aria-labelledby="owner-b-lot-heading">
    <h2 id="owner-b-lot-heading">Kho B theo lô — kiểm chứng DEV</h2>
    <Notice tone="info" title="Chỉ phạm vi kiểm chứng kho">
      Chưa mở bán B theo lô. Quota, mở xe và nạp hàng sử dụng tồn thật trong phiên DEV; trả hàng và giải phóng qua Đối soát chuyến.
    </Notice>
    <Button disabled={offline || busy || !!pending} onClick={() => void work(() => reload())}>Tải lại dữ liệu kho B theo lô</Button>
    {pending && <section className="panel panel-content" aria-label="Khôi phục yêu cầu kho B theo lô">
      <p>Yêu cầu gốc: {pending.commandId} · {names[pending.kind]}</p>
      <Button disabled={offline || busy} onClick={() => resolve(pending, true)}>Tra cứu yêu cầu gốc</Button>
      <Button disabled={offline || busy} onClick={() => resolve(pending, false)}>Gửi lại đúng yêu cầu gốc</Button>
    </section>}
    {!offline && catalog && <>
      <div className="field"><label htmlFor="owner-b-lot-trip">Chuyến kho B theo lô</label>
        <select id="owner-b-lot-trip" value={tripId} disabled={!enabled} onChange={e => changeTrip(e.currentTarget.value)}>
          {!catalog.trips.length && <option value="">Không có chuyến phù hợp</option>}
          {catalog.trips.map(t => <option key={t.id} value={t.id}>{t.code}</option>)}
        </select></div>
      <form onSubmit={e => submit(e, 'quota')} className="panel-content">
        <div className="field"><label htmlFor="owner-b-lot-pair">Cặp kho và SKU đã chuẩn bị</label>
          <select id="owner-b-lot-pair" value={pairKey} disabled={!enabled || !tripId}
            onChange={e => { setPairKey(e.currentTarget.value); setPrecheck(null) }}>
            <option value="">Chọn cặp kho/SKU</option>{catalog.pairs.map(p =>
              <option key={p.warehouseId + ':' + p.skuId} value={p.warehouseId + ':' + p.skuId}>{p.warehouseCode} · {p.skuCode}</option>)}
          </select></div>
        <Button disabled={!enabled || !tripId || !pair} onClick={check}>Kiểm tra tồn khả dụng theo lô</Button>
        {pre && <p>Ngày {precheck?.businessDate.slice(0, 10)} · asOf {precheck?.asOf} · khả dụng {pre.eligibleFree ?? 'Chưa rõ'} EA · {pre.vehicleOpening}
          {pre.reasons.length > 0 && ' · ' + pre.reasons.join(', ')}</p>}
        <Field label="Số lượng cấp quota theo lô" inputMode="numeric" value={quota}
          disabled={!enabled || !quotaAllowed} onChange={e => setQuota(e.currentTarget.value)} />
        <Button type="submit" variant="primary" disabled={!enabled || !quotaAllowed || !positive(quota) ||
          Number(quota) > Number(pre?.eligibleFree)}>Cấp quota theo lô</Button>
      </form>
      <div className="app03-table-scroll"><table className="app03-handoff-table" aria-label="Quota B theo lô">
        <thead><tr><th>Kho / SKU</th><th>Quota EA</th><th>Giữ tại kho</th><th>Đã nạp</th><th>Hợp lệ còn giữ</th><th>Mở xe</th></tr></thead>
        <tbody>{rights.map(r => <tr key={r.right.id}>
          <td>{r.right.warehouseCode} · {r.right.skuCode}</td><td>{r.right.granted}</td>
          <td>{r.right.warehouseHeld}</td><td>{r.right.loaded}</td><td>{r.eligibleHeld}</td><td>{r.opening}</td>
        </tr>)}</tbody>
      </table></div>
      <div className="field"><label htmlFor="owner-b-lot-right">Quota B để mở xe hoặc nạp</label>
        <select id="owner-b-lot-right" value={rightId} disabled={!enabled} onChange={e => { setRightId(e.currentTarget.value); setConfirmed(false) }}>
          <option value="">Chọn quota</option>{rights.map(r => <option key={r.right.id} value={r.right.id}>
            {r.right.warehouseCode} · {r.right.skuCode} · {r.right.id}</option>)}
        </select></div>
      {selected && <p>Lô đủ hạn còn giữ: {selected.right.lots.map(l => l.code + ' (' + l.quantity + ' EA)').join(', ') || 'Không có'}</p>}
      <form onSubmit={e => submit(e, 'open')}>
        <label><input type="checkbox" checked={confirmed} disabled={!enabled || !canOpen}
          onChange={e => setConfirmed(e.currentTarget.checked)} /> Xác nhận xe thực sự trống cho SKU (0 EA / 0 VND)</label>
        <Button type="submit" disabled={!enabled || !canOpen || !confirmed}>Mở xe 0/0</Button>
      </form>
      <form onSubmit={e => submit(e, 'load')} className="panel-content">
        <Field label="Số lượng nạp B theo lô" inputMode="numeric" value={amount} disabled={!enabled || !canLoad}
          onChange={e => setAmount(e.currentTarget.value)} />
        <Button variant="primary" type="submit" disabled={!enabled || !canLoad || !positive(amount) ||
          Number(amount) > Number(selected?.eligibleHeld)}>Nạp hàng theo lô</Button>
      </form>
      {tripId && <a className="button button-secondary" href={'/work/settlement?trip=' + tripId}>Đối soát chuyến và trả hàng</a>}
    </>}
    {offline && <p role="status">Đang ngoại tuyến. Không ghi nghiệp vụ.</p>}
    {notice && <p role="status">{notice}</p>}
  </section>
}
