import { useEffect, useRef, useState, type FormEvent } from 'react'
import { Button, Field } from '../ui/controls'
import { ReceiptReadiness } from './ReceiptReadiness'
import { SalesReadinessPrecheck } from './SalesReadinessPrecheck'
import { BReadinessPrecheck } from './BReadinessPrecheck'
import { forgetPending, pendingJson, rememberPending, requestSalesApi, type Identity } from '../sales/customer-api'

const api = '/api/synthetic/app03/goods-receipts'
type Pair = { warehouseId: string; warehouseCode: string; skuId: string; skuCode: string; skuName: string
  baseUom: string; step: string; quantity: string; value: string; allocated: string; receiveOnly: boolean }
type Catalog = { businessDate: string; asOf: string; pairs: Pair[] }
type Line = { skuId: string; quantity: string; lotCode: string; expiry: string; unitCost: string }
type Fields = { warehouseId: string; sourceNumber: string; note: string; confirmed: boolean; lines: Line[] }
type Pending = Fields & { commandId: string }
type Outcome = { httpStatus: number; code: string; id: string | null }
type Header = { id: string; sourceNumber: string; actorId: string; warehouseCode: string; businessDate: string
  note: string | null; occurredAtUtc: string; value: string; lineCount: number }
type Detail = { header: Header; asOf: string; lines: (Line & { sourceLineId: string; lineNumber: number
  skuCode: string; baseUom: string; amount: string; currentQuantity: string; currentValue: string })[] }

const uuid = /^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i
const newLine = (): Line => ({ skuId: '', quantity: '', lotCode: '', expiry: '', unitCost: '' })
const empty = (): Fields => ({ warehouseId: '', sourceNumber: '', note: '', confirmed: false, lines: [newLine()] })
const messages: Record<string, string> = {
  RECEIPT_FIELDS_INVALID: 'Kiểm tra mã nguồn, kho và xác nhận thực nhận.',
  SOURCE_ALREADY_USED: 'Mã chứng từ nguồn đã được dùng trong tenant này.',
  RECEIPT_PAIR_NOT_READY: 'Cặp kho và SKU chưa sẵn sàng nhận hàng.',
  RECEIPT_LINE_INVALID: 'Kiểm tra số lượng, bước đơn vị, lô, hạn dùng và đơn giá vốn.',
  RECEIPT_VALUE_INVALID: 'Thành tiền phải là số VND nguyên dương trong giới hạn.',
  LOT_EXPIRY_CONFLICT: 'Lô đã tồn tại với hạn dùng khác.',
  RECEIPT_STOCK_OVERFLOW: 'Số lượng hoặc giá trị tồn vượt giới hạn lưu trữ.',
  COMMAND_ID_INVALID: 'Mã yêu cầu không hợp lệ.',
  COMMAND_PAYLOAD_CONFLICT: 'Mã yêu cầu đã được dùng cho nội dung khác. Phiếu đang nhập chưa được ghi.',
}

function restore(key: string): Pending | null {
  try {
    const p = JSON.parse(pendingJson(key) ?? 'null') as Pending | null
    return p && uuid.test(p.commandId) && uuid.test(p.warehouseId) && typeof p.sourceNumber === 'string'
      && typeof p.note === 'string' && p.confirmed === true && Array.isArray(p.lines) && p.lines.length > 0
      && p.lines.length <= 100 && p.lines.every(l => uuid.test(l.skuId) && [l.quantity, l.lotCode, l.expiry, l.unitCost]
        .every(v => typeof v === 'string')) ? p : null
  } catch { return null }
}

export async function receiptHash(identity: Identity, p: Pending) {
  const fields = ['APP03-GR-v1', identity.tenantId, identity.actorId, p.commandId.toLowerCase(),
    p.warehouseId.toLowerCase(), p.sourceNumber, p.note, p.confirmed ? '1' : '0', String(p.lines.length)]
  for (const l of p.lines) fields.push(l.skuId.toLowerCase(), l.quantity, l.lotCode, l.expiry, l.unitCost)
  const encode = (s: string) => btoa(Array.from(new TextEncoder().encode(s), b => String.fromCharCode(b)).join(''))
  const bytes = await crypto.subtle.digest('SHA-256', new TextEncoder().encode(fields.map(encode).join('\n')))
  return Array.from(new Uint8Array(bytes), b => b.toString(16).padStart(2, '0')).join('')
}

// Preview only; preserve exact decimal strings on the wire. Server always recalculates.
function amount(line: Line): bigint | null {
  if (!/^\d{1,15}(\.\d{1,3})?$/.test(line.quantity) || !/^\d{1,15}$/.test(line.unitCost)) return null
  const [whole, fractional = ''] = line.quantity.split('.')
  const q = BigInt(whole) * 1000n + BigInt(fractional.padEnd(3, '0'))
  const p = BigInt(line.unitCost)
  const value = q * p
  return q > 0n && p > 0n && value % 1000n === 0n && value / 1000n <= 999999999999999n ? value / 1000n : null
}
const vnd = (v: bigint) => v.toLocaleString('vi-VN') + ' VND'

export function GoodsReceiptWorkspace({ token, identity, offline }: { token: string; identity: Identity; offline: boolean }) {
  const key = 'app03.goods-receipt.pending.v1.' + JSON.stringify([identity.sessionId, identity.tenantId, identity.actorId])
  const [pending, setPending] = useState(() => restore(key))
  const [fields, setFields] = useState<Fields>(() => pending ?? empty())
  const [catalog, setCatalog] = useState<Catalog | null>(null)
  const [history, setHistory] = useState<Header[]>([])
  const [detail, setDetail] = useState<Detail | null>(null)
  const [selected, setSelected] = useState('')
  const [filter, setFilter] = useState('')
  const [refresh, setRefresh] = useState(0)
  const [loadError, setLoadError] = useState('')
  const [feedback, setFeedback] = useState('')
  const [error, setError] = useState('')
  const [busy, setBusy] = useState(false)
  const [readinessBlocked, setReadinessBlocked] = useState(false)
  const [salesReadinessBlocked, setSalesReadinessBlocked] = useState(false)
  const inFlight = useRef(false)

  useEffect(() => {
    let active = true
    setCatalog(null); setHistory([]); setDetail(null); setLoadError('')
    if (!offline) {
      void Promise.all([requestSalesApi(api, token, '/catalog'), requestSalesApi(api, token, '')])
        .then(async ([c, h]) => {
          if (!c.ok || !h.ok) throw new Error('Receipt data unavailable')
          const [cat, rows] = await Promise.all([c.json() as Promise<Catalog>, h.json() as Promise<Header[]>])
          if (!Array.isArray(cat.pairs) || !Array.isArray(rows)) throw new Error('Invalid receipt data')
          if (active) { setCatalog(cat); setHistory(rows) }
        }).catch(() => { if (active) setLoadError('Không tải được dữ liệu nhập hàng. Kiểm tra kết nối và quyền hiện hành.') })
    }
    return () => { active = false }
  }, [token, offline, refresh])

  useEffect(() => {
    let active = true
    setDetail(null)
    if (!offline && selected) {
      void requestSalesApi(api, token, '/' + selected).then(async response => {
        if (!response.ok) throw new Error('Receipt detail unavailable')
        const d = await response.json() as Detail
        if (active && d.header.id === selected) setDetail(d)
      }).catch(() => { if (active) setError('Không đọc được chi tiết phiếu.') })
    }
    return () => { active = false }
  }, [token, offline, selected, refresh])

  function reload() { setRefresh(n => n + 1) }
  function patch(change: Partial<Fields>) {
    setFields(f => ({ ...f, ...change, confirmed: false }))
    setError(''); setFeedback('')
  }
  function updateLine(i: number, change: Partial<Line>) {
    setFields(f => ({ ...f, confirmed: false, lines: f.lines.map((l, j) => i === j ? { ...l, ...change } : l) }))
    setError(''); setFeedback('')
  }
  async function resolve(command: Pending, lookup: boolean) {
    if (inFlight.current || offline || !navigator.onLine) return
    inFlight.current = true; setBusy(true); setError(''); setFeedback('')
    try {
      const hash = await receiptHash(identity, command)
      const response = await requestSalesApi(api, token,
        lookup ? '/commands/' + command.commandId + '?hash=' + hash : '/post',
        lookup ? undefined : JSON.stringify(command))
      if (lookup && response.status === 404) {
        setFeedback('Chưa tìm thấy kết quả đã lưu. Có thể gửi lại đúng yêu cầu gốc.')
        return
      }
      if (![200, 409, 422].includes(response.status)) throw new Error('Unknown')
      const o = await response.json() as Outcome
      const applied = o.httpStatus === 200 && o.code === 'APPLIED' && typeof o.id === 'string' && uuid.test(o.id)
      const rejected = o.httpStatus === 409 && ['SOURCE_ALREADY_USED', 'COMMAND_PAYLOAD_CONFLICT'].includes(o.code)
        || o.httpStatus === 422 && Object.hasOwn(messages, o.code)
      // Lookup maps stored terminal rejections to HTTP 200, but payload conflicts
      // remain HTTP 409. Never clear pending on an inconsistent envelope.
      const expectedStatus = lookup && o.code !== 'COMMAND_PAYLOAD_CONFLICT' ? 200 : o.httpStatus
      if (expectedStatus !== response.status || (!applied && !rejected)) throw new Error('Unknown outcome')
      forgetPending(key, command.commandId); setPending(null)
      if (applied) {
        setFields(empty()); setSelected(o.id!); setFilter(command.sourceNumber.trim().toUpperCase())
        setFeedback('Đã ghi phiếu nhập hàng vào cơ sở dữ liệu.'); reload()
      } else {
        setFields(f => ({ ...f, confirmed: false }))
        setError(messages[o.code] ?? o.code)
      }
    } catch {
      setFeedback('Chưa rõ kết quả ghi phiếu. Tra cứu hoặc gửi lại đúng yêu cầu gốc; không tạo phiếu khác.')
    } finally { inFlight.current = false; setBusy(false) }
  }
  function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    if (offline || !navigator.onLine || pending || inFlight.current || readinessBlocked || salesReadinessBlocked || !catalog || !fields.confirmed) return
    const command = { ...fields, commandId: crypto.randomUUID() }
    rememberPending(key, command); setPending(command)
    void resolve(command, false)
  }
  const disabled = offline || busy || pending !== null || !catalog || readinessBlocked || salesReadinessBlocked
  const pairs = catalog?.pairs.filter(p => p.warehouseId === fields.warehouseId) ?? []
  const warehouses = [...new Map((catalog?.pairs ?? []).map(p => [p.warehouseId, p.warehouseCode])).entries()]
  const amounts = fields.lines.map(amount)
  const total = amounts.every(a => a !== null) ? amounts.reduce<bigint>((sum, a) => sum + (a ?? 0n), 0n) : null
  const valid = !!fields.warehouseId && fields.lines.every(l => pairs.some(p => p.skuId === l.skuId)
    && l.lotCode.trim() && l.expiry && amount(l) !== null)
  return <>
    <section className="panel panel-content" aria-labelledby="goods-receipt-title">
      <h2 id="goods-receipt-title">Nhập hàng</h2>
      <p>DEV · Cặp kho/SKU đang hoạt động hoặc đã chuẩn bị riêng để nhận hàng. Giá vốn VND, không phải giá bán hoặc VAT.</p>
      {catalog && !offline && <p>Ngày nghiệp vụ: {catalog.businessDate.slice(0, 10)}</p>}
      {offline && <p role="status">Đang ngoại tuyến. Không gửi yêu cầu hoặc đọc tồn.</p>}
      {loadError && <p role="alert">{loadError}</p>}
      <ReceiptReadiness token={token} identity={identity} offline={offline} disabled={busy || pending !== null || salesReadinessBlocked}
        readyPairs={catalog?.pairs ?? []} refresh={refresh} onPrepared={reload} onPendingChange={setReadinessBlocked} />
      <SalesReadinessPrecheck key={JSON.stringify([identity.sessionId, identity.tenantId, identity.actorId])}
        token={token} identity={identity} offline={offline} disabled={busy || pending !== null || readinessBlocked}
        refresh={refresh} onApplied={reload} onPendingChange={setSalesReadinessBlocked} />
      <BReadinessPrecheck key={JSON.stringify([identity.sessionId, identity.tenantId, identity.actorId, refresh, offline])}
        token={token} offline={offline} warehouses={catalog?.pairs ?? []} refresh={refresh} />
      <form className="panel-content" onSubmit={submit}>
        <Field label="Mã chứng từ nguồn" required maxLength={80} disabled={disabled} value={fields.sourceNumber}
          onChange={e => patch({ sourceNumber: e.currentTarget.value })} />
        <label>Kho nhận
          <select required disabled={disabled} value={fields.warehouseId}
            onChange={e => patch({ warehouseId: e.currentTarget.value, lines: [newLine()] })}>
            <option value="">Chọn kho đủ điều kiện</option>
            {warehouses.map(([id, code]) => <option key={id} value={id}>{code}</option>)}
          </select>
        </label>
        <Field label="Ghi chú" maxLength={500} disabled={disabled} value={fields.note}
          onChange={e => patch({ note: e.currentTarget.value })} />
        <div className="app03-table-scroll">
          <table className="app03-handoff-table" aria-label="Dòng nhập hàng">
            <thead><tr><th>STT</th><th>SKU</th><th>ĐVT / bước</th><th>Số lượng</th><th>Lô</th><th>Hạn dùng</th><th>Đơn giá vốn</th><th>Thành tiền</th><th>Thao tác</th></tr></thead>
            <tbody>{fields.lines.map((l, i) => {
              const p = pairs.find(v => v.skuId === l.skuId)
              return <tr key={i}>
                <td data-label="STT">{i + 1}</td>
                <td data-label="SKU"><select aria-label={'SKU dòng ' + (i + 1)} required disabled={disabled} value={l.skuId}
                  onChange={e => updateLine(i, { skuId: e.currentTarget.value })}>
                  <option value="">Chọn SKU</option>
                  {pairs.map(v => <option key={v.skuId} value={v.skuId}>{v.skuCode} · {v.skuName}{v.receiveOnly ? ' · Chỉ nhận hàng' : ''}</option>)}
                </select></td>
                <td data-label="ĐVT / bước">{p ? p.baseUom + ' / ' + p.step : '—'}</td>
                <td data-label="Số lượng"><input aria-label={'Số lượng dòng ' + (i + 1)} required inputMode="decimal" maxLength={19}
                  disabled={disabled} value={l.quantity} onChange={e => updateLine(i, { quantity: e.currentTarget.value })} /></td>
                <td data-label="Lô"><input aria-label={'Lô dòng ' + (i + 1)} required maxLength={64} disabled={disabled}
                  value={l.lotCode} onChange={e => updateLine(i, { lotCode: e.currentTarget.value })} /></td>
                <td data-label="Hạn dùng"><input aria-label={'Hạn dùng dòng ' + (i + 1)} type="date" required disabled={disabled}
                  value={l.expiry} onChange={e => updateLine(i, { expiry: e.currentTarget.value })} /></td>
                <td data-label="Đơn giá vốn"><input aria-label={'Đơn giá vốn dòng ' + (i + 1)} required inputMode="numeric" maxLength={15}
                  disabled={disabled} value={l.unitCost} onChange={e => updateLine(i, { unitCost: e.currentTarget.value })} /></td>
                <td data-label="Thành tiền">{amounts[i] !== null ? vnd(amounts[i]!) : '—'}</td>
                <td data-label="Thao tác"><Button type="button" disabled={disabled || fields.lines.length === 1}
                  onClick={() => patch({ lines: fields.lines.filter((_, j) => j !== i) })}>Bỏ dòng {i + 1}</Button></td>
              </tr>
            })}</tbody>
          </table>
        </div>
        <Button type="button" disabled={disabled || fields.lines.length >= 100} onClick={() => patch({ lines: [...fields.lines, newLine()] })}>Thêm dòng</Button>
        <p>Tổng dự kiến: <strong>{total === null ? '—' : vnd(total)}</strong> · máy chủ tính lại khi ghi</p>
        <label><input type="checkbox" disabled={disabled} checked={fields.confirmed}
          onChange={e => { const confirmed = e.currentTarget.checked; setFields(f => ({ ...f, confirmed })) }} /> Đã kiểm đếm và thực nhận</label>
        <div className="button-row">
          <Button type="submit" variant="primary" disabled={disabled || !valid || !fields.confirmed}>Ghi phiếu nhập</Button>
          <Button type="button" disabled={disabled} onClick={() => { setFields(empty()); setError(''); setFeedback('') }}>Nhập mới</Button>
        </div>
      </form>
      {error && <p role="alert">{error}</p>}
      {feedback && <p role="status">{feedback}</p>}
      {pending && <section className="panel panel-content" aria-label="Khôi phục yêu cầu">
        <p>Yêu cầu chưa xác nhận: {pending.commandId}</p>
        <div className="button-row">
          <Button disabled={busy || offline} onClick={() => { void resolve(pending, true) }}>Tra cứu kết quả</Button>
          <Button disabled={busy || offline} onClick={() => { void resolve(pending, false) }}>Gửi lại yêu cầu gốc</Button>
        </div>
      </section>}
    </section>
    {!offline && catalog && <>
      <section className="panel panel-content" aria-labelledby="receipt-stock">
        <h2 id="receipt-stock">Tồn kho đủ điều kiện nhập</h2>
        <p>As of (UTC nghiệp vụ): {catalog.asOf}</p>
        <div className="app03-table-scroll"><table className="app03-handoff-table" aria-label="Tồn kho">
          <thead><tr><th>Kho</th><th>SKU</th><th>Tồn vật lý</th><th>Giá trị VND</th><th>Đã phân bổ</th><th>Phạm vi</th></tr></thead>
          <tbody>{catalog.pairs.map(p => <tr key={p.warehouseId + p.skuId}><td data-label="Kho">{p.warehouseCode}</td>
            <td data-label="SKU">{p.skuCode}</td><td data-label="Tồn vật lý">{p.quantity} {p.baseUom}</td>
            <td data-label="Giá trị VND">{p.value}</td><td data-label="Đã phân bổ">{p.receiveOnly ? "Không áp dụng" : p.allocated}</td>
            <td data-label="Phạm vi">{p.receiveOnly ? "Sẵn sàng nhập / Chưa mở bán" : "Kho/SKU hoạt động"}</td></tr>)}</tbody>
        </table></div>
      </section>
      <section className="panel panel-content" aria-labelledby="receipt-history">
        <h2 id="receipt-history">Lịch sử phiếu nhập</h2>
        <Button disabled={busy} onClick={reload}>Tải lại</Button>
        <Field label="Tìm phiếu nhập" value={filter} onChange={e => setFilter(e.currentTarget.value)} />
        <div className="app03-table-scroll"><table className="app03-handoff-table" aria-label="Lịch sử phiếu nhập">
          <thead><tr><th>Mã nguồn</th><th>Ngày</th><th>Kho</th><th>Giá trị VND</th><th>Dòng</th></tr></thead>
          <tbody>{history.filter(h => h.sourceNumber.includes(filter.trim().toUpperCase())).map(h => <tr key={h.id}>
            <td data-label="Mã nguồn"><Button onClick={() => setSelected(h.id)}>{h.sourceNumber}</Button></td>
            <td data-label="Ngày">{h.businessDate.slice(0, 10)}</td><td data-label="Kho">{h.warehouseCode}</td>
            <td data-label="Giá trị VND">{h.value}</td><td data-label="Dòng">{h.lineCount}</td></tr>)}</tbody>
        </table></div>
        {detail && <section aria-label="Chi tiết phiếu nhập" className="panel panel-content">
          <h3>{detail.header.sourceNumber}</h3>
          <p>Nguồn: {detail.header.id} · {detail.header.actorId} · {detail.header.warehouseCode}</p>
          <p>{detail.header.note}</p><p>As of (UTC nghiệp vụ): {detail.asOf}</p>
          <div className="app03-table-scroll"><table className="app03-handoff-table" aria-label="Chi tiết phiếu nhập">
            <thead><tr><th>SKU</th><th>Lô / hạn</th><th>Số lượng</th><th>Đơn giá VND</th><th>Thành tiền VND</th><th>Tồn hiện tại</th><th>Giá trị hiện tại VND</th></tr></thead>
            <tbody>{detail.lines.map(l => <tr key={l.sourceLineId}><td data-label="SKU">{l.skuCode}</td>
              <td data-label="Lô / hạn">{l.lotCode} / {l.expiry.slice(0, 10)}</td><td data-label="Số lượng">{l.quantity} {l.baseUom}</td>
              <td data-label="Đơn giá VND">{l.unitCost}</td><td data-label="Thành tiền VND">{l.amount}</td>
              <td data-label="Tồn hiện tại">{l.currentQuantity} {l.baseUom}</td><td data-label="Giá trị hiện tại VND">{l.currentValue}</td></tr>)}</tbody>
          </table></div>
        </section>}
      </section>
    </>}
  </>
}
