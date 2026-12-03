import { useEffect, useId, useRef, useState } from 'react'
import { Button, Field } from '../ui/controls'
import { forgetPending, pendingJson, rememberPending, requestSalesApi, type Identity } from '../sales/customer-api'

type Quote = { skuId: string; unitPrice: string; taxRate: string }
type ProposalInput = {
  commandId: string; customerId: string; expectedVersion: number; effectiveFromUtc: string
  effectiveUntilUtc: string; taxMode: string; orderDiscount: string; termsDays: number
  creditCap: string; quotes: Quote[]; confirmed: boolean
}
type Proposal = { id: string; maker: string; hash: string; proposedAtUtc: string
  input: ProposalInput; planId: string | null; checker: string | null; approvedAtUtc: string | null }
type Catalog = { asOf: string; customers: { id: string; code: string; name: string; version: number }[]
  skus: { id: string; code: string; name: string; baseUom: string }[]; proposals: Proposal[] }
type Pending = { commandId: string; path: '/propose' | '/approve'; body: string }
type Outcome = { httpStatus: number; code: string; id: string | null; replayed: boolean }

const blankQuote = (): Quote => ({ skuId: '', unitPrice: '', taxRate: '' })
const newForm = () => ({ customerId: '', effectiveFromUtc: '', effectiveUntilUtc: '', taxMode: '',
  orderDiscount: '', termsDays: '', creditCap: '', quotes: [blankQuote()], confirmed: false })
const messages: Record<string, string> = {
  COMMERCIAL_FIELDS_INVALID: 'Thiếu hoặc sai giá trị bắt buộc.',
  COMMERCIAL_WINDOW_STALE: 'Thời điểm hiệu lực đã qua. Lập đề xuất mới.',
  COMMERCIAL_CUSTOMER_UNAVAILABLE: 'Khách hàng không thuộc phạm vi cấu hình A này.',
  COMMERCIAL_SKU_UNAVAILABLE: 'SKU chưa đủ điều kiện A hoặc ngoài phạm vi.',
  COMMERCIAL_VERSION_STALE: 'Phiên bản đã thay đổi. Tải lại và lập đề xuất mới.',
  COMMERCIAL_QUOTE_SET_INCOMPLETE: 'Cần giữ đầy đủ các SKU đã cấu hình trước đó.',
  COMMERCIAL_PROPOSAL_UNAVAILABLE: 'Không tìm thấy đề xuất trong tenant hiện tại.',
  COMMERCIAL_ALREADY_APPROVED: 'Đề xuất đã được duyệt.',
  COMMERCIAL_SELF_APPROVAL: 'Người lập không được tự duyệt.',
  COMMERCIAL_PROPOSAL_CHANGED: 'Nội dung đề xuất không khớp. Tải lại.',
}
function restore(key: string): Pending | null {
  try {
    const p = JSON.parse(pendingJson(key) ?? 'null') as Pending | null
    return p && ['/propose', '/approve'].includes(p.path) && typeof p.commandId === 'string'
      && JSON.parse(p.body).commandId === p.commandId ? p : null
  } catch { return null }
}
function validUtcInstant(value: string) {
  const match = /^(\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2})(?:\.\d{1,7})?Z$/.exec(value)
  if (!match || match[0] !== value || value.startsWith('0000-')) return false
  const at = Date.parse(value)
  return Number.isFinite(at) && new Date(at).toISOString().slice(0, 19) === match[1]
}
function status(p: Proposal, now: string, proposals: Proposal[]) {
  if (!p.planId) return 'Chưa duyệt'
  const at = Date.parse(now), from = Date.parse(p.input.effectiveFromUtc), until = Date.parse(p.input.effectiveUntilUtc)
  if (at < from) return 'Đã duyệt · Chưa hiệu lực'
  if (proposals.some(q => q.planId && q.input.customerId === p.input.customerId
    && q.input.expectedVersion > p.input.expectedVersion && Date.parse(q.input.effectiveFromUtc) <= at))
    return 'Đã có phiên bản mới hơn'
  return at >= until ? 'Hết hiệu lực' : 'Đang hiệu lực'
}
export function CommercialWorkspace({ token, identity, offline, maker, checker, lane = 'a' }: {
  token: string; identity: Identity; offline: boolean; maker: boolean; checker: boolean; lane?: 'a' | 'b'
}) {
  const api = '/api/synthetic/app03/commercial-' + lane
  const isB = lane === 'b'
  const title = isB ? 'Giá bán B — thu đủ tiền' : 'Giá và điều khoản A'
  const key = 'app03.commercial-' + lane + '.pending.' + JSON.stringify([identity.sessionId, identity.tenantId, identity.actorId])
  const prefix = useId()
  const [catalog, setCatalog] = useState<Catalog | null>(null)
  const [form, setForm] = useState(newForm)
  const [pending, setPending] = useState<Pending | null>(() => restore(key))
  const [busy, setBusy] = useState(false)
  const [notice, setNotice] = useState('')
  const [reload, setReload] = useState(0)
  const [selected, setSelected] = useState('')
  const [approveConfirmed, setApproveConfirmed] = useState(false)
  const inFlight = useRef(false)
  useEffect(() => {
    let alive = true
    setCatalog(null)
    if (!offline) void requestSalesApi(api, token, '').then(async response => {
      if (!response.ok) throw new Error('HTTP ' + response.status)
      const data = await response.json() as Catalog
      if (!Array.isArray(data.customers) || !Array.isArray(data.skus) || !Array.isArray(data.proposals))
        throw new Error('Invalid catalog')
      if (alive) setCatalog(data)
    }).catch(() => { if (alive) setNotice('Không tải được cấu hình ' + lane.toUpperCase() + '. Kiểm tra phiên và kết nối.') })
    return () => { alive = false }
  }, [api, token, offline, reload])

  const currentCustomer = catalog?.customers.find(c => c.id === form.customerId)
  const proposal = catalog?.proposals.find(p => p.id === selected)
  const disabled = offline || busy || !!pending || !catalog
  function change<K extends keyof ReturnType<typeof newForm>>(field: K, value: ReturnType<typeof newForm>[K]) {
    setForm(f => ({ ...f, [field]: value, confirmed: field === 'confirmed' ? value as boolean : false }))
  }
  function quote(index: number, field: keyof Quote, value: string) {
    setForm(f => ({ ...f, confirmed: false, quotes: f.quotes.map((q, i) => i === index ? { ...q, [field]: value } : q) }))
  }
  async function resolve(p: Pending, lookup: boolean) {
    if (offline || inFlight.current) return
    inFlight.current = true
    setBusy(true); setNotice('')
    try {
      const response = await requestSalesApi(api, token, lookup ? '/commands/' + p.commandId : p.path,
        lookup ? undefined : p.body)
      if (lookup && response.status === 404) {
        setNotice('Chưa tìm thấy kết quả. Chỉ gửi lại đúng yêu cầu gốc nếu cần.'); return
      }
      const result = await response.json() as Outcome
      const applied = response.ok && result.httpStatus === 200 && result.code === 'APPLIED' && !!result.id
      const rejected = (lookup ? response.ok : [400, 404, 409].includes(response.status))
        && [400, 404, 409].includes(result.httpStatus) && Object.hasOwn(messages, result.code)
      if (!applied && !rejected) {
        setNotice('Chưa xác định được kết quả (' + (result.code ?? response.status) + '). Giữ nguyên yêu cầu gốc.'); return
      }
      forgetPending(key, p.commandId); setPending(null)
      setNotice(applied ? (p.path === '/propose' ? 'Đã lưu đề xuất; chưa có hiệu lực thương mại.'
        : 'Đã duyệt và ghi phiên bản chính sách.') + ' Mã nguồn: ' + result.id
        : (isB ? messages[result.code].replace('cấu hình A', 'cấu hình B').replace('điều kiện A', 'điều kiện B') : messages[result.code]) + ' (' + result.code + ')')
      if (applied && p.path === '/propose') setForm(newForm())
      setApproveConfirmed(false); setReload(n => n + 1)
    } catch { setNotice('Chưa rõ kết quả. Tra cứu hoặc gửi lại nguyên yêu cầu, không tạo mã mới.') }
    finally { inFlight.current = false; setBusy(false) }
  }
  function submit(path: Pending['path'], body: object) {
    if (disabled || inFlight.current) return
    const commandId = crypto.randomUUID()
    const p = { commandId, path, body: JSON.stringify({ ...body, commandId }) }
    rememberPending(key, p); setPending(p); void resolve(p, false)
  }
  function propose() {
    if (!currentCustomer || !form.confirmed) {
      setNotice('Chọn khách hàng và xác nhận nội dung đề xuất.'); return
    }
    // Invalid int/DateTimeOffset JSON is rejected before a durable command
    // outcome exists. Validate those wire types before retaining a pending ID.
    const days = Number(form.termsDays)
    if (!/^\d+$/.test(form.termsDays) || !Number.isInteger(days) || days < 0 || days > 365) {
      setNotice('Số ngày thanh toán phải là số nguyên từ 0 đến 365.'); return
    }
    if (!validUtcInstant(form.effectiveFromUtc) || !validUtcInstant(form.effectiveUntilUtc)) {
      setNotice('Nhập thời điểm UTC hợp lệ theo YYYY-MM-DDTHH:mm:ssZ (tối đa 7 chữ số phần giây).'); return
    }
    if (isB && (form.taxMode !== 'EXCLUSIVE' || !/^0+$/.test(form.orderDiscount)
      || days !== 0 || !/^0+(?:\.0{1,4})?$/.test(form.creditCap)
      || form.quotes.some(q => !/^\d+(?:\.0{1,4})?$/.test(q.unitPrice) || Number(q.unitPrice) <= 0
        || !/^0+(?:\.0{1,6})?$/.test(q.taxRate)))) {
      setNotice('B chỉ nhận giá VND nguyên dương, EXCLUSIVE, thuế, chiết khấu, ngày thanh toán và tín dụng bằng 0.'); return
    }
    submit('/propose', { ...form, termsDays: days, expectedVersion: currentCustomer.version })
  }
  function customerName(id: string) {
    const c = catalog?.customers.find(row => row.id === id)
    return c ? c.code + ' — ' + c.name : id
  }
  function skuName(id: string) {
    const k = catalog?.skus.find(row => row.id === id)
    return k ? k.code + ' — ' + k.name + ' / ' + k.baseUom : id
  }

  return <section className="panel-content" aria-label={title}>
    <h2>{title}</h2>
    {isB ? <p>Phạm vi B01C: SKU có lô, EA nguyên, giá VND nguyên dương. Thu đủ tiền, không thuế, chiết khấu hay tín dụng.
      Duyệt giá không mở quyền bán B hoặc cấp quota.</p> : <p>Chỉ cấu hình cho SKU đã chuẩn bị tồn bán A và khách hàng thuộc phạm vi 01B.
      Giá VND theo đơn vị cơ sở; hạn mức là trần giá trị một đơn A, không phải hạn mức công nợ.</p>}
    <div className="button-row">
      <Button disabled={offline || busy} onClick={() => setReload(n => n + 1)}>Tải lại</Button>
      {catalog && !offline && <span>Thời điểm nghiệp vụ UTC: {catalog.asOf}</span>}
    </div>
    {offline && <p role="status">Ngoại tuyến — không đọc hoặc gửi cấu hình thương mại.</p>}
    {notice && <p role="status">{notice}</p>}
    {pending && <div role="status">
      <p>Yêu cầu chưa xác định: {pending.commandId}</p>
      <div className="button-row">
        <Button disabled={offline || busy} onClick={() => void resolve(pending, true)}>Tra cứu kết quả</Button>
        <Button disabled={offline || busy} onClick={() => void resolve(pending, false)}>Gửi lại yêu cầu gốc</Button>
      </div>
    </div>}
    {!offline && catalog && <>
      {maker && <form onSubmit={event => { event.preventDefault(); propose() }}>
        <h3>Lập đề xuất thương mại</h3>
        {!catalog.customers.length && <p>Chưa có khách hàng đủ điều kiện.</p>}
        {!catalog.skus.length && <p>{isB ? 'Chưa có SKU đủ điều kiện B01C.' : 'Chưa có SKU A_STOCK_READY.'}</p>}
        <fieldset disabled={disabled}>
          <div className="field">
            <label htmlFor={prefix + '-customer'}>Khách hàng</label>
            <select id={prefix + '-customer'} required value={form.customerId}
              onChange={e => change('customerId', e.currentTarget.value)}>
              <option value="">Chọn khách hàng</option>
              {catalog.customers.map(c => <option key={c.id} value={c.id}>{c.code} — {c.name} · v{c.version}</option>)}
            </select>
          </div>
          <Field label="Hiệu lực từ (UTC)" required value={form.effectiveFromUtc}
            placeholder="YYYY-MM-DDTHH:mm:ssZ" onChange={e => change('effectiveFromUtc', e.currentTarget.value)} />
          <Button onClick={() => change('effectiveFromUtc', catalog.asOf)}>Dùng thời điểm nghiệp vụ</Button>
          <Field label="Hiệu lực đến (UTC, không bao gồm)" required value={form.effectiveUntilUtc}
            placeholder="YYYY-MM-DDTHH:mm:ssZ" onChange={e => change('effectiveUntilUtc', e.currentTarget.value)} />
          <div className="field">
            <label htmlFor={prefix + '-tax'}>Chế độ thuế</label>
            <select id={prefix + '-tax'} required value={form.taxMode} onChange={e => change('taxMode', e.currentTarget.value)}>
              <option value="">Chọn chế độ</option><option value="EXCLUSIVE">Chưa gồm thuế</option>
              {!isB && <option value="INCLUSIVE">Đã gồm thuế</option>}
            </select>
          </div>
          <Field label="Chiết khấu cố định toàn đơn (VND)" required inputMode="numeric"
            value={form.orderDiscount} onChange={e => change('orderDiscount', e.currentTarget.value)} />
          <Field label={isB ? "Số ngày thanh toán B (phải 0)" : "Số ngày thanh toán (0–365)"} required inputMode="numeric"
            value={form.termsDays} onChange={e => change('termsDays', e.currentTarget.value)} />
          <Field label={isB ? "Tín dụng B (VND, phải 0)" : "Trần giá trị một đơn A (VND)"} required inputMode="decimal"
            value={form.creditCap} onChange={e => change('creditCap', e.currentTarget.value)} />
          <h4>Giá theo SKU (đầy đủ tập SKU của phiên bản)</h4>
          {form.quotes.map((q, i) => <div key={i} className="panel-content">
            <div className="field"><label htmlFor={prefix + '-sku-' + i}>SKU {i + 1}</label>
              <select id={prefix + '-sku-' + i} required value={q.skuId}
                onChange={e => quote(i, 'skuId', e.currentTarget.value)}>
                <option value="">Chọn SKU</option>
                {catalog.skus.map(k => <option key={k.id} value={k.id}>{k.code} — {k.name} / {k.baseUom}</option>)}
              </select>
            </div>
            <Field label={'Đơn giá VND ' + (i + 1)} required inputMode="decimal" value={q.unitPrice}
              onChange={e => quote(i, 'unitPrice', e.currentTarget.value)} />
            <Field label={'Thuế suất ' + (i + 1)} required inputMode="decimal" value={q.taxRate}
              help="Tỷ lệ từ 0 đến 1; ví dụ 0.08 là 8%. Không tự điền mức thuế."
              onChange={e => quote(i, 'taxRate', e.currentTarget.value)} />
            <Button disabled={form.quotes.length === 1}
              onClick={() => setForm(f => ({ ...f, confirmed: false, quotes: f.quotes.filter((_, j) => j !== i) }))}>Bỏ dòng</Button>
          </div>)}
          <Button disabled={form.quotes.length >= 24}
            onClick={() => setForm(f => ({ ...f, confirmed: false, quotes: [...f.quotes, blankQuote()] }))}>Thêm SKU</Button>
          <p><label><input type="checkbox" checked={form.confirmed}
            onChange={e => change('confirmed', e.currentTarget.checked)} /> Tôi xác nhận nội dung đề xuất.</label></p>
          <Button variant="primary" type="submit" disabled={!form.confirmed || !currentCustomer}>Lưu đề xuất</Button>
        </fieldset>
      </form>}
      <h3>Đề xuất và các phiên bản đã duyệt</h3>
      {catalog.proposals.length === 0 ? <p>Chưa có đề xuất.</p> : <div className="field">
        <label htmlFor={prefix + '-proposal'}>Chọn đề xuất để xem chi tiết</label>
        <select id={prefix + '-proposal'} value={selected} disabled={busy || !!pending}
          onChange={e => { setSelected(e.currentTarget.value); setApproveConfirmed(false) }}>
          <option value="">Chọn đề xuất</option>
          {catalog.proposals.map(p => <option key={p.id} value={p.id}>{customerName(p.input.customerId)} · v{p.input.expectedVersion + 1} · {status(p, catalog.asOf, catalog.proposals)} · {p.id}</option>)}
        </select>
      </div>}
      {proposal && <>
        <dl>
          <dt>Khách hàng</dt><dd>{customerName(proposal.input.customerId)}</dd>
          <dt>Phiên bản</dt><dd>{proposal.input.expectedVersion + 1} — {status(proposal, catalog.asOf, catalog.proposals)}</dd>
          <dt>Người lập / người duyệt</dt><dd>{proposal.maker} / {proposal.checker ?? 'Chưa duyệt'}</dd>
          <dt>Hiệu lực UTC</dt><dd>{proposal.input.effectiveFromUtc} — {proposal.input.effectiveUntilUtc}</dd>
          <dt>Thuế</dt><dd>{proposal.input.taxMode}</dd>
          <dt>Chiết khấu toàn đơn (VND)</dt><dd>{proposal.input.orderDiscount}</dd>
          <dt>Điều khoản thanh toán</dt><dd>{proposal.input.termsDays} ngày</dd>
          <dt>{isB ? "Tín dụng B (VND)" : "Trần giá trị đơn A (VND)"}</dt><dd>{proposal.input.creditCap}</dd>
          <dt>Hash nội dung</dt><dd style={{ overflowWrap: 'anywhere' }}>{proposal.hash}</dd>
          <dt>Plan ID</dt><dd>{proposal.planId ?? 'Chưa có'}</dd>
        </dl>
        <ul>{proposal.input.quotes.map(q => <li key={q.skuId}>{skuName(q.skuId)}: {q.unitPrice} VND; thuế suất {q.taxRate}</li>)}</ul>
        {checker && !proposal.planId && proposal.maker.toLowerCase() !== identity.actorId.toLowerCase() &&
          <fieldset disabled={disabled}>
            <legend>Phê duyệt độc lập</legend>
            <label><input type="checkbox" checked={approveConfirmed}
              onChange={e => setApproveConfirmed(e.currentTarget.checked)} /> Tôi đã đối chiếu toàn bộ đề xuất này.</label>
            <div className="button-row"><Button variant="primary" disabled={!approveConfirmed}
              onClick={() => submit('/approve', { proposalId: proposal.id, proposalHash: proposal.hash, confirmed: true })}>Phê duyệt chính sách</Button></div>
          </fieldset>}
      </>}
    </>}
  </section>
}
