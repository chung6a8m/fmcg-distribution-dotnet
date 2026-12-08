import { useEffect, useRef, useState, type FormEvent } from 'react'
import { Button } from '../ui/controls'
import { requestSalesApi, type Identity } from '../sales/customer-api'
import { decodeCashSale, readSaleJournal, terminalCashOutcome, whole,
  type CashOutcome, type CashSale, type PendingCashSale, type SaleJournal } from './owner-b-cash-sale'

const api = '/api/synthetic/app03/b-cash'
type Trip = { tripId: string; label: string; canSell?: boolean }
type Binding = { shipToSnapshotId: string; customerId: string; customerLabel: string;
  selectionId: string; outletId: string | null; addressLabel: string }
type Bound = Identity & { tripId: string; bound: Binding[] }
type Line = { tripManifestLineId: string; skuId: string; skuLabel: string;
  availableQuantity: number; unitPrice: number; lotTracked: boolean }
type Source = { sourceId: string; commandId: string; quantity: number; payable: number }
type Catalog = Identity & { tripId: string; snapshotId: string | null; lines: Line[]; recentSales: Source[] }
const originalKey = (value: string) => value.length > 0 && value.length <= 128 && !/[\\/\s?#]/.test(value)
const money = (n: number) => n.toLocaleString('vi-VN') + ' VND'

export function OwnerBCashSale({ token, identity, offline, requestedTrip, onTripChange }: {
  token: string; identity: Identity; offline: boolean; requestedTrip: string | null; onTripChange: (id: string) => void
}) {
  const key = 'app03.w3b.original.v1.' + JSON.stringify([identity.sessionId, identity.tenantId, identity.actorId])
  function stored(): SaleJournal {
    try { return readSaleJournal(localStorage, key, identity.actorId) }
    catch { return { pending: null, invalid: true } }
  }
  const [journal, setJournal] = useState(stored)
  const [trips, setTrips] = useState<Trip[]>([])
  const [trip, setTrip] = useState('')
  const [bindings, setBindings] = useState<Binding[]>([])
  const [snapshot, setSnapshot] = useState('')
  const [catalog, setCatalog] = useState<Catalog | null>(null)
  const [manifest, setManifest] = useState('')
  const [quantity, setQuantity] = useState('')
  const [cash, setCash] = useState('')
  const [counted, setCounted] = useState(false)
  const [busy, setBusy] = useState(true)
  const [notice, setNotice] = useState('')
  const [lookupId, setLookupId] = useState('')
  const [result, setResult] = useState<{ commandId: string; outcome: CashOutcome } | null>(null)
  const active = useRef(false)
  const choice = bindings.find(b => b.shipToSnapshotId === snapshot)
  const line = catalog?.lines.find(l => l.tripManifestLineId === manifest)
  const payable = line && whole(Number(quantity)) && /^\d+$/.test(quantity) ? line.unitPrice * Number(quantity) : 0
  const valid = !!line && line.lotTracked && whole(line.unitPrice) && whole(payable) &&
    Number(quantity) <= line.availableQuantity && /^\d+$/.test(cash) && whole(Number(cash)) &&
    Number(cash) === payable && !!choice && catalog?.snapshotId === snapshot
  const blocked = offline || busy || journal.invalid || !!journal.pending || !navigator.locks

  async function read<T>(path: string): Promise<T> {
    const response = await requestSalesApi(api, token, path)
    if (!response.ok) throw new Error('Scoped read ' + response.status)
    return response.json() as Promise<T>
  }
  function scope(data: Identity & { tripId: string }, selected: string) {
    if (data.tenantId !== identity.tenantId || data.actorId !== identity.actorId ||
        data.sessionId !== identity.sessionId || data.tripId !== selected)
      throw new Error('Sale workspace scope drift')
  }
  async function loadCatalog(selected: string, binding?: Binding) {
    const params = binding ? new URLSearchParams({ customerId: binding.customerId,
      snapshotId: binding.shipToSnapshotId, selectionId: binding.selectionId,
      ...(binding.outletId ? { outletId: binding.outletId } : {}) }) : null
    const data = await read<Catalog>('/trips/' + selected + '/sale-workspace' + (params ? '?' + params : ''))
    scope(data, selected)
    if (data.snapshotId !== (binding?.shipToSnapshotId ?? null)) throw new Error('Snapshot drift')
    return data
  }
  async function loadTrip(selected: string, rows: Trip[]) {
    setCatalog(null); setBindings([]); setSnapshot(''); setManifest(''); setCounted(false)
    setTrip(selected); onTripChange(selected)
    if (!selected) return
    const data = await loadCatalog(selected)
    if (rows.find(t => t.tripId === selected)?.canSell === true) {
      const bound = await read<Bound>('/trips/' + selected)
      scope(bound, selected)
      setBindings(bound.bound)
    }
    setCatalog(data)
  }
  async function reload(preferred: string | null) {
    // A failed refresh must not leave an earlier counted quote actionable.
    setCatalog(null); setBindings([]); setSnapshot(''); setManifest(''); setCounted(false)
    const rows = await read<Trip[]>('/trips')
    setTrips(rows)
    if (preferred && !rows.some(t => t.tripId === preferred)) {
      setTrip(''); setCatalog(null); setBindings([]); setNotice('Chuyến yêu cầu không còn thuộc phạm vi hiện hành.')
      return
    }
    await loadTrip(preferred || rows[0]?.tripId || '', rows)
  }
  useEffect(() => {
    const sync = () => setJournal(stored())
    window.addEventListener('storage', sync)
    return () => window.removeEventListener('storage', sync)
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [key])
  useEffect(() => {
    if (offline) { setCatalog(null); setBindings([]); setCounted(false); setBusy(false); return }
    let live = true
    setBusy(true)
    void reload(stored().pending?.command.tripId ?? requestedTrip).catch(() => {
      if (live) setNotice('Không đọc được phạm vi bán hiện hành.')
    }).finally(() => { if (live) setBusy(false) })
    return () => { live = false }
    // Signed session key remounts this workspace; effect performs reads only.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [key, token, offline])
  async function work(action: () => Promise<void>) {
    if (offline || !navigator.onLine || active.current) return
    active.current = true; setBusy(true); setNotice('')
    try { await action() }
    catch { setNotice('Chưa xác định kết quả hoặc không đọc được quyền hiện hành. Giữ nguyên lệnh gốc nếu có.') }
    finally { active.current = false; setBusy(false) }
  }
  function path(command: Pick<CashSale, 'tripId' | 'producerId' | 'commandId'>) {
    return '/sales/' + [command.tripId, command.producerId, command.commandId].map(encodeURIComponent).join('/')
  }
  async function resolve(original: PendingCashSale, lookup: boolean) {
    const response = await requestSalesApi(api, token, lookup ? path(original.command) : '/sales',
      lookup ? undefined : original.body)
    if (lookup && response.status === 404) {
      setNotice('Không thấy kết quả gốc. Chỉ được gửi lại đúng mã và nội dung gốc.'); return
    }
    if (response.status === 409) {
      setNotice('Xung đột lệnh gốc. Không đổi mã hoặc nội dung để gửi lại.'); return
    }
    if (!response.ok) throw new Error('Unresolved original')
    const outcome = await response.json() as CashOutcome
    if (!terminalCashOutcome(outcome)) throw new Error('Nonterminal or invalid original response')
    if (localStorage.getItem(key) !== original.body) throw new Error('Original journal changed')
    localStorage.removeItem(key)
    setJournal(stored())
    setResult({ commandId: original.command.commandId, outcome })
    setCounted(false)
    if (outcome.status === 'APPLIED') {
      setQuantity(''); setCash('')
      setNotice('Đã ghi bán B và thực thu. Tiền đang thuộc CUSTODY, chưa nộp quỹ.')
    } else setNotice('Lệnh bị từ chối: ' + outcome.reasonCode + '. Không ghi bán hoặc tiền.')
    try { await reload(original.command.tripId) }
    catch { setCatalog(null); setBindings([]); setNotice('Đã có kết quả gốc; tải lại dữ liệu trước khi tiếp tục.') }
  }
  function recover(original: PendingCashSale, lookup: boolean) {
    void work(async () => {
      if (!navigator.locks) throw new Error('Original journal lock unavailable')
      await navigator.locks.request(key, async () => {
        const current = stored()
        setJournal(current)
        if (current.invalid || current.pending?.body !== original.body || !navigator.onLine) return
        await resolve(original, lookup)
      })
    })
  }
  function submit(event: FormEvent) {
    event.preventDefault()
    if (blocked || !valid || !counted || !choice || !line || !navigator.onLine ||
        !trips.some(t => t.tripId === trip && t.canSell)) return
    const commandId = crypto.randomUUID()
    const command: CashSale = { producerId: identity.actorId, commandId, sourceNumber: 'W3B-' + commandId,
      tripId: trip, customerId: choice.customerId, shipToSnapshotId: choice.shipToSnapshotId,
      selectionId: choice.selectionId, outletId: choice.outletId, tripManifestLineId: line.tripManifestLineId,
      skuId: line.skuId, baseQuantity: Number(quantity), countedCashAmount: Number(cash), currency: 'VND', counted: true }
    const original = decodeCashSale(JSON.stringify(command), identity.actorId)
    if (!original) return
    void work(async () => {
      // Do not queue a stale confirmed sale behind a different tab's sale.
      await navigator.locks.request(key, { ifAvailable: true }, async lock => {
        const current = stored()
        setJournal(current)
        if (!lock) {
          setCounted(false)
          setNotice('Một cửa sổ khác đang xử lý lệnh bán B. Kiểm tra lại dữ liệu và xác nhận tiền trước khi gửi.')
          return
        }
        if (current.invalid || current.pending || !navigator.onLine) { setCounted(false); return }
        localStorage.setItem(key, original.body)
        if (localStorage.getItem(key) !== original.body) throw new Error('Cannot persist original')
        setJournal(stored()); setCounted(false); setResult(null)
        await resolve(original, false)
      })
    })
  }
  function lookupOriginal(commandId: string) {
    void work(async () => {
      if (!trip || !originalKey(commandId)) return
      setResult(null)
      const response = await requestSalesApi(api, token,
        path({ tripId: trip, producerId: identity.actorId, commandId }))
      if (response.status === 404) { setNotice('Không thấy lệnh W3A trong phạm vi này.'); return }
      if (!response.ok) throw new Error('Lookup denied')
      const outcome = await response.json() as CashOutcome
      if (!terminalCashOutcome(outcome)) throw new Error('Invalid outcome')
      setResult({ commandId, outcome })
    })
  }
  return <section className="panel panel-content" aria-labelledby="w3b-title">
    <h2 id="w3b-title">Bán B tiền mặt</h2>
    <p>DEV · Bán và giao hàng theo lô / FEFO. Tự kiểm đếm thực thu; thủ quỹ kiểm đếm độc lập khi nộp quỹ.</p>
    <a className="button button-secondary" href="/work/b-address">Gắn địa chỉ giao B</a>
    {offline && <p role="status">Ngoại tuyến: không ghi bán hoặc gửi lại lệnh.</p>}
    {(journal.invalid || !navigator.locks) && <p role="alert">Không thể bảo toàn hồ sơ lệnh gốc. Đã khóa ghi bán; không xóa hồ sơ để tạo lệnh mới.</p>}
    {journal.pending && <section className="panel panel-content" aria-label="Khôi phục bán B gốc">
      <p>Mã yêu cầu {journal.pending.command.commandId} · {journal.pending.command.baseQuantity} EA · {money(journal.pending.command.countedCashAmount)}</p>
      <p>Chuyến {journal.pending.command.tripId}. Chưa xác định kết quả.</p>
      <div className="button-row">
        <Button disabled={offline || busy || journal.invalid || !navigator.locks} onClick={() => recover(journal.pending!, true)}>Tra cứu lệnh bán gốc</Button>
        <Button disabled={offline || busy || journal.invalid || !navigator.locks} onClick={() => recover(journal.pending!, false)}>Gửi lại đúng lệnh bán gốc</Button>
      </div>
    </section>}
    {notice && <p role="status">{notice}</p>}
    {!offline && <>
      <div className="field"><label htmlFor="w3b-trip">Chuyến B được phân công</label>
        <select id="w3b-trip" value={trip} disabled={busy || !!journal.pending} onChange={e => {
          const next = e.currentTarget.value; setResult(null)
          void work(() => loadTrip(next, trips))
        }}>
          <option value="">Chọn chuyến</option>{trips.map(t => <option key={t.tripId} value={t.tripId}>{t.label}{t.canSell ? '' : ' · Chỉ tra cứu'}</option>)}
        </select>
      </div>
      <Button disabled={busy || !!journal.pending} onClick={() => void work(() => reload(trip || null))}>Tải lại dữ liệu bán B</Button>
      {catalog && trips.some(t => t.tripId === trip && t.canSell) && <form onSubmit={submit}>
        <fieldset disabled={blocked}>
          <div className="field"><label htmlFor="w3b-binding">Địa chỉ giao B đã gắn</label>
            <select id="w3b-binding" value={snapshot} onChange={e => {
              const id = e.currentTarget.value; const b = bindings.find(x => x.shipToSnapshotId === id)
              setSnapshot(id); setManifest(''); setCounted(false); setCatalog(null)
              void work(async () => setCatalog(await loadCatalog(trip, b)))
            }}><option value="">Chọn địa chỉ</option>{bindings.map(b => <option key={b.shipToSnapshotId} value={b.shipToSnapshotId}>{b.customerLabel} · {b.addressLabel}</option>)}</select>
          </div>
          <div className="field"><label htmlFor="w3b-line">Dòng hàng B theo lô</label>
            <select id="w3b-line" value={manifest} onChange={e => { setManifest(e.currentTarget.value); setCounted(false) }}>
              <option value="">Chọn dòng hàng</option>{catalog.lines.map(l => <option key={l.tripManifestLineId} value={l.tripManifestLineId}>{l.skuLabel} · Còn {l.availableQuantity} EA · {money(l.unitPrice)}/EA</option>)}
            </select>
          </div>
          <div className="field"><label htmlFor="w3b-qty">Số lượng bán (EA)</label>
            <input id="w3b-qty" inputMode="numeric" pattern="[0-9]*" value={quantity} onChange={e => { setQuantity(e.currentTarget.value); setCounted(false) }} />
          </div>
          <p>Phải trả theo giá hiện hành: <strong>{whole(payable) ? money(payable) : 'Chưa xác định'}</strong>. Server kiểm tra lại giá, tồn và quota khi ghi.</p>
          <div className="field"><label htmlFor="w3b-cash">Tiền mặt thực đếm (VND)</label>
            <input id="w3b-cash" inputMode="numeric" pattern="[0-9]*" value={cash} onChange={e => { setCash(e.currentTarget.value); setCounted(false) }} />
          </div>
          {cash && !valid && <p role="status">Kiểm tra số lượng, giá và tiền thực đếm phải bằng số phải trả.</p>}
          <label><input type="checkbox" checked={counted} disabled={!valid} onChange={e => setCounted(e.currentTarget.checked)} /> Tôi đã đếm đủ số tiền mặt thực nhận.</label>
          <Button type="submit" variant="primary" disabled={blocked || !valid || !counted}>Ghi bán và thực thu B</Button>
        </fieldset>
      </form>}
      {catalog && <section aria-labelledby="w3b-history">
        <h3 id="w3b-history">Chứng từ bán B tiền mặt đã ghi (tối đa 50 gần nhất)</h3>
        {!catalog.recentSales.length && <p>Chưa có chứng từ W3A của người bán trên chuyến.</p>}
        <ul className="c1-rows">{catalog.recentSales.map(s => <li key={s.sourceId}>
          <div><strong>{s.quantity} EA · {money(s.payable)}</strong>
            <p>Mã nguồn {s.sourceId}</p><p>Mã yêu cầu {s.commandId}</p>
            <Button disabled={busy} onClick={() => lookupOriginal(s.commandId)}>Mở chứng từ gốc</Button>
          </div>
        </li>)}</ul>
        <div className="field"><label htmlFor="w3b-lookup">Mã yêu cầu gốc</label>
          <input id="w3b-lookup" value={lookupId} onChange={e => setLookupId(e.currentTarget.value)} />
        </div>
        <Button disabled={busy || !originalKey(lookupId)} onClick={() => lookupOriginal(lookupId)}>Tra cứu theo mã</Button>
      </section>}
      {result && <section className="panel panel-content" aria-label="Kết quả lệnh bán B">
        <p>Mã yêu cầu {result.commandId} · {result.outcome.outcomeCode}</p>
        {result.outcome.sourceId ? <p>Mã nguồn {result.outcome.sourceId}</p> : <p>Không ghi chứng từ · {result.outcome.reasonCode}</p>}
      </section>}
    </>}
  </section>
}
