import { useEffect, useRef, useState, type FormEvent } from 'react'
import { Button } from '../ui/controls'
import { forgetPending, pendingJson, rememberPending, requestSalesApi, type Identity } from '../sales/customer-api'

const api = '/api/synthetic/app03/b-cash'
const guid = /^[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}$/i
type Trip = { tripId: string; label: string; canSell?: boolean }
type Binding = { addressCommandId: string; shipToSnapshotId: string; customerId: string;
  customerLabel: string; selectionId: string; outletId: string | null; addressLabel: string }
type Proposal = { commandId: string; tripId: string; customerId: string; selectionId: string;
  shipToSnapshotId: string; outletId: string | null; amount: number; currency: 'VND';
  verificationStatus: 'PENDING' | 'VERIFIED'; evidenceRef: string }
type Catalog = Identity & { tripId: string; checkerAuthority: 'OWNER_DECISION_REQUIRED';
  bound: Binding[]; proposals: Proposal[] }
type Pending = { commandId: string; tripId: string; body: string }
type Outcome = { httpStatus: number; code: string; id: string | null; replayed?: boolean }

function restore(key: string): Pending | null {
  try {
    const raw = pendingJson(key)
    if (!raw) return null
    const saved = JSON.parse(raw) as Pending
    const body = JSON.parse(saved.body) as Record<string, unknown>
    return guid.test(saved.commandId) && guid.test(saved.tripId) &&
      body.commandId === saved.commandId && body.tripId === saved.tripId &&
      guid.test(String(body.customerId ?? '')) && guid.test(String(body.selectionId ?? '')) &&
      guid.test(String(body.shipToSnapshotId ?? '')) &&
      (body.outletId === null || guid.test(String(body.outletId ?? ''))) &&
      body.currency === 'VND' && body.counted === true &&
      typeof body.amount === 'number' && Number.isSafeInteger(body.amount) &&
      body.amount > 0 && body.amount <= 999999999999999 &&
      Object.keys(body).sort().join(',') ===
        'amount,commandId,counted,currency,customerId,outletId,selectionId,shipToSnapshotId,tripId'
      ? saved : null
  } catch { return null }
}

export function OwnerBCashProposal({ token, identity, offline }: {
  token: string; identity: Identity; offline: boolean
}) {
  const key = 'app03.b-cash.pending.v1.' +
    JSON.stringify([identity.sessionId, identity.tenantId, identity.actorId])
  const [pending, setPending] = useState<Pending | null>(() => restore(key))
  // Never silently discard a malformed saved money command and generate a new ID.
  const [unknownSaved] = useState(() => !!pendingJson(key) && restore(key) === null)
  const [trips, setTrips] = useState<Trip[]>([])
  const [tripId, setTripId] = useState('')
  const [catalog, setCatalog] = useState<Catalog | null>(null)
  const [snapshot, setSnapshot] = useState('')
  const [amount, setAmount] = useState('')
  const [counted, setCounted] = useState(false)
  const [notice, setNotice] = useState('')
  const [busy, setBusy] = useState(false)
  const inFlight = useRef(false)
  const choice = catalog?.bound.find(b => b.shipToSnapshotId === snapshot)
  const validAmount = /^\d{1,15}$/.test(amount) && Number.isSafeInteger(Number(amount)) &&
    Number(amount) > 0 && Number(amount) <= 999999999999999
  const blocked = offline || busy || pending !== null || unknownSaved

  async function read<T>(path: string): Promise<T> {
    const response = await requestSalesApi(api, token, path)
    if (!response.ok) throw new Error('Scoped cash read: ' + response.status)
    return response.json() as Promise<T>
  }
  function check(data: Catalog, trip: string) {
    if (data.tenantId !== identity.tenantId || data.actorId !== identity.actorId ||
        data.sessionId !== identity.sessionId || data.tripId !== trip ||
        data.checkerAuthority !== 'OWNER_DECISION_REQUIRED')
      throw new Error('Cash proposal identity/authority drift')
    return data
  }
  async function reload(preferred = tripId) {
    const rows = (await read<Trip[]>('/trips')).filter(x => x.canSell === true)
    const current = rows.find(t => t.tripId === preferred)?.tripId ?? rows[0]?.tripId ?? ''
    const data = current ? check(await read<Catalog>('/trips/' + current), current) : null
    setTrips(rows); setTripId(current); setCatalog(data); setSnapshot(''); setCounted(false)
  }
  useEffect(() => {
    let alive = true
    if (offline) { setCatalog(null); setTrips([]); return }
    void (async () => {
      try {
        const rows = (await read<Trip[]>('/trips')).filter(x => x.canSell === true)
        const current = rows.find(t => t.tripId === pending?.tripId)?.tripId ?? rows[0]?.tripId ?? ''
        const data = current ? check(await read<Catalog>('/trips/' + current), current) : null
        if (alive) { setTrips(rows); setTripId(current); setCatalog(data) }
      } catch { if (alive) setNotice('Chưa đọc được đề xuất và phạm vi chuyến hiện hành.') }
    })()
    return () => { alive = false }
    // Signed session identity is the remount key. No business command in this effect.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [token, key, offline])

  async function work(action: () => Promise<void>) {
    if (offline || !navigator.onLine || inFlight.current) return
    inFlight.current = true; setBusy(true); setNotice('')
    try { await action() }
    catch { setNotice('Không rõ kết quả hoặc quyền đã thay đổi. Giữ nguyên lệnh và tra cứu trước khi tiếp tục.') }
    finally { inFlight.current = false; setBusy(false) }
  }
  function resolve(original: Pending, lookup: boolean) {
    void work(async () => {
      const path = lookup ? '/trips/' + original.tripId + '/commands/' + original.commandId : '/proposals'
      const response = await requestSalesApi(api, token, path, lookup ? undefined : original.body)
      if (lookup && response.status === 404) {
        setNotice('Không thấy kết quả lệnh gốc. Chỉ gửi lại chính xác nội dung và mã đó.')
        return
      }
      const result = await response.json() as Outcome
      if (response.status === 409 && result.code === 'COMMAND_PAYLOAD_CONFLICT') {
        setNotice('Xung đột nội dung lệnh. Không được thay mã để gửi lại.')
        return
      }
      if (response.status === 200 && result.httpStatus === 200 && result.code === 'APPLIED' &&
          result.id === original.commandId) {
        forgetPending(key, original.commandId); setPending(null); setCounted(false); setAmount('')
        try { await reload(original.tripId); setNotice('Đã lưu đề xuất PENDING. Chưa xác minh hay thu tiền.') }
        catch { setCatalog(null); setNotice('Đã lưu PENDING; tải lại trước khi làm việc tiếp.') }
      } else if (!lookup && [400, 404, 409].includes(response.status) &&
          result.httpStatus === response.status && typeof result.code === 'string' && result.code.length > 0) {
        forgetPending(key, original.commandId); setPending(null)
        setNotice('Đề xuất bị từ chối: ' + result.code + '. Chưa phát sinh ghi tiền.')
      } else {
        setNotice('Chưa xác định được kết quả. Không tạo lệnh mới.')
      }
    })
  }
  function submit(event: FormEvent) {
    event.preventDefault()
    if (blocked || !counted || !choice || !validAmount || !catalog || !tripId ||
        !trips.some(t => t.tripId === tripId && t.canSell) || inFlight.current) return
    const commandId = crypto.randomUUID()
    const original: Pending = {
      commandId, tripId,
      body: JSON.stringify({ commandId, tripId, customerId: choice.customerId,
        selectionId: choice.selectionId, shipToSnapshotId: choice.shipToSnapshotId,
        outletId: choice.outletId, currency: 'VND', amount: Number(amount), counted: true }),
    }
    rememberPending(key, original); setPending(original); setCounted(false)
    resolve(original, false)
  }

  return <section className="panel panel-content" aria-labelledby="w2-title">
    <h2 id="w2-title">Đề xuất tiền mặt B — kiểm chứng DEV</h2>
    <p>Đề xuất chỉ có trạng thái PENDING; không chứng minh đã thanh toán và không cấp quyền bán B.
      Quyền và phạm vi checker độc lập đang chờ quyết định Owner.</p>
    <a className="button button-secondary" href="/work/b-address">Kiểm tra địa chỉ C1 → D2</a>
    {unknownSaved && <p role="alert">Hồ sơ lệnh tiền đã lưu không hợp lệ; đã khóa tạo lệnh mới để bảo toàn đối soát.</p>}
    {pending && <section className="panel panel-content" aria-label="Khôi phục đề xuất tiền mặt gốc">
      <p>Mã đề xuất {pending.commandId} · Chuyến {pending.tripId}</p>
      <div className="button-row">
        <Button disabled={offline || busy} onClick={() => resolve(pending, true)}>Tra cứu đề xuất gốc</Button>
        <Button disabled={offline || busy} onClick={() => resolve(pending, false)}>Gửi lại đúng đề xuất gốc</Button>
      </div>
    </section>}
    {offline && <p role="status">Ngoại tuyến: không gửi đề xuất tiền.</p>}
    {notice && <p role="status">{notice}</p>}
    <Button disabled={blocked} onClick={() => void work(() => reload())}>Tải lại đề xuất</Button>
    {!offline && <div className="field">
      <label htmlFor="w2-trip">Chuyến B được phân công</label>
      <select id="w2-trip" value={tripId} disabled={blocked} onChange={e => {
        const next = e.currentTarget.value
        setTripId(next); setCatalog(null); setCounted(false)
        void work(async () => setCatalog(check(await read<Catalog>('/trips/' + next), next)))
      }}>
        {!trips.length && <option value="">Không có chuyến hợp lệ</option>}
        {trips.map(t => <option key={t.tripId} value={t.tripId}>{t.label}</option>)}
      </select>
    </div>}
    {catalog && <><form onSubmit={submit}>
      <div className="field">
        <label htmlFor="w2-binding">Địa chỉ D2 đã gắn bất biến</label>
        <select id="w2-binding" value={snapshot} disabled={blocked}
          onChange={e => { setSnapshot(e.currentTarget.value); setCounted(false) }}>
          <option value="">Chọn binding hợp lệ</option>
          {catalog.bound.map(b => <option key={b.shipToSnapshotId} value={b.shipToSnapshotId}>
            {b.customerLabel} · {b.addressLabel}
          </option>)}
        </select>
      </div>
      {choice && <p>Selection {choice.selectionId} · Snapshot {choice.shipToSnapshotId}</p>}
      <div className="field">
        <label htmlFor="w2-amount">Tiền mặt VND đã thực sự đếm để đề xuất</label>
        <input id="w2-amount" inputMode="numeric" pattern="[0-9]*" value={amount} disabled={blocked}
          onChange={e => { setAmount(e.currentTarget.value); setCounted(false) }} />
      </div>
      <label><input type="checkbox" checked={counted} disabled={blocked || !choice || !validAmount}
        onChange={e => setCounted(e.currentTarget.checked)} />
        Tôi đã tự đếm số tiền mặt nêu trên; đây chưa phải xác minh độc lập.</label>
      <Button type="submit" variant="primary" disabled={blocked || !choice || !validAmount || !counted}>
        Lưu đề xuất PENDING
      </Button>
    </form>
    <h3>Đề xuất thuộc người lập và chuyến này</h3>
    {!catalog.proposals.length ? <p>Chưa có đề xuất.</p> :
      <ul>{catalog.proposals.map(p => <li key={p.commandId}>
        {p.amount.toLocaleString('vi-VN')} VND · {p.verificationStatus} · {p.evidenceRef}
        <p>Mã gốc {p.commandId} · Snapshot {p.shipToSnapshotId}</p>
      </li>)}</ul>}
    <p>Không có nút Checker/Verify ở phiên Owner này. Accountant, Cashier hay Commercial Checker
      không mặc nhiên được xác minh chỉ từ vai trò đăng nhập.</p></>}
  </section>
}
