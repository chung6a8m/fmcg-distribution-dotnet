import { useEffect, useRef, useState, type FormEvent } from 'react'
import { Button, Field } from '../ui/controls'
import { forgetPending, pendingJson, rememberPending, requestSalesApi, type Identity } from '../sales/customer-api'

const api = '/api/synthetic/app03/skus'
type Sku = { id: string; code: string; name: string; baseUom: string; isActive: boolean }
type Fields = { code: string; name: string; baseUom: string }
type Pending = Fields & { commandId: string }
type Outcome = { httpStatus: number; code: string; id: string | null }
const empty: Fields = { code: '', name: '', baseUom: '' }
const uuid = /^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i

function restore(key: string): Pending | null {
  try {
    const value = JSON.parse(pendingJson(key) ?? 'null') as Pending | null
    return value && typeof value.commandId === 'string' && uuid.test(value.commandId)
      && typeof value.code === 'string' && typeof value.name === 'string'
      && typeof value.baseUom === 'string' ? value : null
  } catch { return null }
}

export function SkuWorkspace({ token, identity, offline }: { token: string; identity: Identity; offline: boolean }) {
  const key = 'app03.sku.pending.v1.' + JSON.stringify([identity.sessionId, identity.tenantId, identity.actorId])
  const [pending, setPending] = useState(() => restore(key))
  const [fields, setFields] = useState<Fields>(() => pending ?? empty)
  const [rows, setRows] = useState<Sku[] | null>(null)
  const [filter, setFilter] = useState('')
  const [refresh, setRefresh] = useState(0)
  const [loadError, setLoadError] = useState('')
  const [feedback, setFeedback] = useState('')
  const [error, setError] = useState('')
  const [busy, setBusy] = useState(false)
  const inFlight = useRef(false)
  const codeField = useRef<HTMLInputElement>(null)

  useEffect(() => {
    let active = true
    setRows(null)
    setLoadError('')
    if (!offline) {
      void requestSalesApi(api, token, '').then(async response => {
        if (!response.ok) throw new Error('SKU catalog unavailable')
        const data = await response.json() as Sku[]
        if (!Array.isArray(data)) throw new Error('Invalid SKU list')
        if (active) setRows(data)
      }).catch(() => { if (active) setLoadError('Không tải được danh mục từ API. Kiểm tra kết nối rồi tải lại.') })
    }
    return () => { active = false }
  }, [token, offline, refresh])

  useEffect(() => {
    if (error === 'SKU_CODE_IN_USE' || error === 'SKU_FIELDS_INVALID') codeField.current?.focus()
  }, [error])

  function change(field: keyof Fields, value: string) {
    setFields(previous => ({ ...previous, [field]: value }))
    setError('')
    setFeedback('')
  }

  async function resolve(command: Pending, lookup: boolean) {
    if (inFlight.current || offline || !navigator.onLine) return
    inFlight.current = true
    setBusy(true)
    setError('')
    setFeedback('')
    try {
      const response = await requestSalesApi(api, token, lookup ? '/commands/' + command.commandId : '/create',
        lookup ? undefined : JSON.stringify(command))
      if (lookup && response.status === 404) {
        setFeedback('Chưa tìm thấy kết quả đã lưu. Chỉ gửi lại yêu cầu gốc khi muốn tiếp tục.')
        return
      }
      if (lookup ? !response.ok : ![200, 400, 409].includes(response.status))
        throw new Error('Unknown result')
      const outcome = await response.json() as Outcome
      if (!lookup && outcome.httpStatus !== response.status) throw new Error('Unknown result')
      const applied = outcome.httpStatus === 200 && outcome.code === 'APPLIED'
        && typeof outcome.id === 'string' && uuid.test(outcome.id)
      const rejected = (outcome.httpStatus === 400 && ['SKU_FIELDS_INVALID', 'COMMAND_ID_INVALID'].includes(outcome.code))
        || (outcome.httpStatus === 409 && outcome.code === 'SKU_CODE_IN_USE')
      if (!applied && !rejected) throw new Error('Unknown or conflicting result')
      forgetPending(key, command.commandId)
      setPending(null)
      if (applied) {
        setFields(empty)
        setFilter(command.code.trim().toUpperCase())
        setFeedback('Đã lưu hàng hóa vào cơ sở dữ liệu.')
        setRows(null)
        setRefresh(value => value + 1)
      } else {
        setError(outcome.code)
      }
    } catch {
      setFeedback('Chưa rõ kết quả lưu hàng hóa. Tra cứu hoặc gửi lại đúng yêu cầu gốc.')
    } finally {
      inFlight.current = false
      setBusy(false)
    }
  }

  function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    if (offline || !navigator.onLine || pending || inFlight.current || rows === null) return
    const command: Pending = { ...fields, commandId: crypto.randomUUID() }
    rememberPending(key, command)
    setPending(command)
    void resolve(command, false)
  }

  const query = filter.trim().toLocaleLowerCase('vi-VN')
  const visible = rows?.filter(row => [row.code, row.name, row.baseUom]
    .some(value => value.toLocaleLowerCase('vi-VN').includes(query))) ?? []
  const disabled = busy || offline || pending !== null
  return <>
    <section className="panel panel-content" aria-labelledby="sku-create">
      <h2 id="sku-create">Tạo hàng hóa (SKU)</h2>
      <p>SKU mới chưa kích hoạt bán hàng. Chưa thiết lập giá, tồn kho hoặc quy đổi đơn vị.</p>
      <form className="panel-content" aria-labelledby="sku-create" onSubmit={submit}>
        <Field ref={codeField} label="Mã hàng" name="code" maxLength={32} required disabled={disabled}
          value={fields.code} onChange={event => change('code', event.currentTarget.value)}
          help="Chữ cái A–Z, số, dấu gạch ngang hoặc gạch dưới."
          error={error === 'SKU_CODE_IN_USE' ? 'Mã hàng đã được sử dụng trong tenant này.' : undefined} />
        <Field label="Tên hàng" name="name" maxLength={256} required disabled={disabled}
          value={fields.name} onChange={event => change('name', event.currentTarget.value)} />
        <Field label="Đơn vị tính cơ sở" name="baseUom" maxLength={24} required disabled={disabled}
          value={fields.baseUom} onChange={event => change('baseUom', event.currentTarget.value)} />
        <div className="button-row">
          <Button type="submit" variant="primary" disabled={disabled || rows === null}>Lưu hàng hóa</Button>
          <Button disabled={disabled} onClick={() => { setFields(empty); setError(''); setFeedback(''); codeField.current?.focus() }}>
            Nhập lại
          </Button>
        </div>
      </form>
      {error && <p role="alert">{error === 'SKU_CODE_IN_USE' ? 'Không lưu: trùng mã hàng.'
        : error === 'SKU_FIELDS_INVALID' ? 'Kiểm tra mã hàng, tên hàng và đơn vị tính cơ sở.'
          : 'Yêu cầu không hợp lệ. Hãy nhập lại.'}</p>}
      {feedback && <p role="status">{feedback}</p>}
      {pending && <section aria-label="Khôi phục yêu cầu" className="panel panel-content">
        <p>Yêu cầu chưa xác nhận: {pending.commandId}</p>
        <div className="button-row">
          <Button disabled={offline || busy} onClick={() => { void resolve(pending, true) }}>Tra cứu kết quả</Button>
          <Button disabled={offline || busy} onClick={() => { void resolve(pending, false) }}>Gửi lại yêu cầu gốc</Button>
        </div>
      </section>}
      {offline && <p role="status">Đang ngoại tuyến. Không ghi hoặc đọc dữ liệu danh mục khi mất kết nối.</p>}
    </section>
    <section className="panel panel-content" aria-labelledby="sku-list">
      <div className="panel-heading">
        <h2 id="sku-list">Danh sách hàng hóa</h2>
        <Button disabled={offline || busy} onClick={() => { setRows(null); setRefresh(value => value + 1) }}>Tải lại</Button>
      </div>
      <Field label="Tìm hàng hóa" value={filter} disabled={offline}
        onChange={event => setFilter(event.currentTarget.value)} placeholder="Mã, tên hoặc đơn vị tính" />
      {!offline && loadError && <p role="alert">{loadError}</p>}
      {!offline && !loadError && rows === null && <p role="status">Đang tải danh mục…</p>}
      {!offline && rows !== null && <>
        <p role="status">{visible.length} / {rows.length} hàng hóa</p>
        <div className="app03-table-scroll">
          <table className="app03-handoff-table" aria-label="Danh sách hàng hóa">
            <thead><tr><th scope="col">Mã hàng</th><th scope="col">Tên hàng</th><th scope="col">Đơn vị tính cơ sở</th>
              <th scope="col">Trạng thái</th></tr></thead>
            <tbody>{visible.map(row => <tr key={row.id}>
              <td data-label="Mã hàng">{row.code}</td><td data-label="Tên hàng">{row.name}</td>
              <td data-label="Đơn vị tính cơ sở">{row.baseUom}</td>
              <td data-label="Trạng thái">{row.isActive ? 'Đang hoạt động' : 'Chưa kích hoạt'}</td>
            </tr>)}</tbody>
          </table>
        </div>
        {visible.length === 0 && <p>Không tìm thấy hàng hóa.</p>}
      </>}
    </section>
  </>
}
