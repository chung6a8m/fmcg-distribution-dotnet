import { useEffect, useRef, useState, type FormEvent } from 'react'
import { Button, Field } from '../ui/controls'
import { forgetPending, pendingJson, rememberPending, requestSalesApi, type Identity } from '../sales/customer-api'

const api = '/api/synthetic/app03/warehouses'
type Warehouse = { id: string; code: string; isActive: boolean; version: string; canEdit: boolean }
type Fields = { id: string | null; version: string | null; code: string }
type Pending = Fields & { commandId: string }
type Outcome = { httpStatus: number; code: string; id: string | null }
const empty: Fields = { id: null, version: null, code: '' }
const uuid = /^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i
const version = /^[0-9a-f]{16}$/i
const messages: Record<string, string> = {
  WAREHOUSE_FIELDS_INVALID: 'Kiểm tra mã kho.',
  WAREHOUSE_CODE_IN_USE: 'Mã đã được sử dụng cho một vị trí hàng trong tenant này.',
  WAREHOUSE_NOT_FOUND: 'Không tìm thấy kho trong tenant này.',
  WAREHOUSE_READ_ONLY: 'Kho hiện hữu, đang hoạt động hoặc đã chuẩn bị nhận hàng không được đổi mã.',
  STALE_VERSION: 'Kho đã thay đổi. Chọn lại kho từ danh sách mới trước khi sửa tiếp.',
  COMMAND_ID_INVALID: 'Mã yêu cầu không hợp lệ.',
  COMMAND_PAYLOAD_CONFLICT: 'Mã yêu cầu đã được sử dụng cho nội dung khác. Nội dung đang nhập chưa được lưu.',
}

function restore(key: string): Pending | null {
  try {
    const value = JSON.parse(pendingJson(key) ?? 'null') as Pending | null
    return value && typeof value.commandId === 'string' && uuid.test(value.commandId)
      && typeof value.code === 'string'
      && (value.id === null && value.version === null || typeof value.id === 'string' && uuid.test(value.id)
        && typeof value.version === 'string' && version.test(value.version)) ? value : null
  } catch { return null }
}

export function WarehouseWorkspace({ token, identity, offline }: { token: string; identity: Identity; offline: boolean }) {
  const key = 'app03.warehouse.pending.v1.' + JSON.stringify([identity.sessionId, identity.tenantId, identity.actorId])
  const [pending, setPending] = useState(() => restore(key))
  const [fields, setFields] = useState<Fields>(() => pending ?? empty)
  const [rows, setRows] = useState<Warehouse[] | null>(null)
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
        if (!response.ok) throw new Error('Warehouse catalog unavailable')
        const data = await response.json() as Warehouse[]
        if (!Array.isArray(data)) throw new Error('Invalid warehouse list')
        if (active) setRows(data)
      }).catch(() => { if (active) setLoadError('Không tải được danh mục từ API. Kiểm tra kết nối rồi tải lại.') })
    }
    return () => { active = false }
  }, [token, offline, refresh])

  useEffect(() => {
    if (error === 'WAREHOUSE_CODE_IN_USE' || error === 'WAREHOUSE_FIELDS_INVALID') codeField.current?.focus()
  }, [error])

  function reload() {
    setRows(null)
    setRefresh(value => value + 1)
  }

  function reset(row?: Warehouse) {
    setFields(row ? { id: row.id, code: row.code, version: row.version } : empty)
    setError('')
    setFeedback('')
    codeField.current?.focus()
  }

  async function resolve(command: Pending, lookup: boolean) {
    if (inFlight.current || offline || !navigator.onLine) return
    inFlight.current = true
    setBusy(true)
    setError('')
    setFeedback('')
    try {
      const response = await requestSalesApi(api, token, lookup ? '/commands/' + command.commandId : '/save',
        lookup ? undefined : JSON.stringify(command))
      if (lookup && response.status === 404) {
        setFeedback('Chưa tìm thấy kết quả đã lưu. Chỉ gửi lại yêu cầu gốc khi muốn tiếp tục.')
        return
      }
      if (lookup ? !response.ok : ![200, 400, 404, 409].includes(response.status))
        throw new Error('Unknown result')
      const outcome = await response.json() as Outcome
      if (!lookup && outcome.httpStatus !== response.status) throw new Error('Unknown result')
      const applied = outcome.httpStatus === 200 && outcome.code === 'APPLIED'
        && typeof outcome.id === 'string' && uuid.test(outcome.id)
        && (command.id === null || outcome.id === command.id)
      const rejected = (outcome.httpStatus === 400 && ['WAREHOUSE_FIELDS_INVALID', 'COMMAND_ID_INVALID'].includes(outcome.code))
        || (outcome.httpStatus === 404 && outcome.code === 'WAREHOUSE_NOT_FOUND')
        || (outcome.httpStatus === 409 && ['WAREHOUSE_CODE_IN_USE', 'WAREHOUSE_READ_ONLY', 'STALE_VERSION'].includes(outcome.code))
        // A confirmed same-ID/different-payload conflict is not a lost ACK.
        // Looking up that ID could return APPLIED for the other payload.
        || (!lookup && outcome.httpStatus === 409 && outcome.code === 'COMMAND_PAYLOAD_CONFLICT')
      if (!applied && !rejected) throw new Error('Unknown or conflicting result')
      forgetPending(key, command.commandId)
      setPending(null)
      if (applied) {
        setFields(empty)
        setFilter(command.code.trim().toUpperCase())
        setFeedback('Đã lưu kho vào cơ sở dữ liệu.')
        reload()
      } else {
        setError(outcome.code)
        if (['WAREHOUSE_NOT_FOUND', 'WAREHOUSE_READ_ONLY', 'STALE_VERSION'].includes(outcome.code)) {
          setFields(empty)
          reload()
        }
      }
    } catch {
      setFeedback('Chưa rõ kết quả lưu kho. Tra cứu hoặc gửi lại đúng yêu cầu gốc.')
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

  const query = filter.trim().toUpperCase()
  const visible = rows?.filter(row => row.code.toUpperCase().includes(query)) ?? []
  const disabled = busy || offline || pending !== null
  return <>
    <section className="panel panel-content" aria-labelledby="warehouse-save">
      <h2 id="warehouse-save">{fields.id ? 'Sửa kho' : 'Thêm kho'}</h2>
      <p>Kho mới chưa kích hoạt. Chỉ đổi mã kho mới tạo, chưa chuẩn bị nhận hàng; dùng màn Nhập hàng để mở tồn 0/0.</p>
      <form className="panel-content" aria-labelledby="warehouse-save" onSubmit={submit}>
        <Field ref={codeField} label="Mã kho" name="code" maxLength={32} required disabled={disabled}
          value={fields.code} onChange={event => { const code = event.currentTarget.value; setFields(previous => ({ ...previous, code })); setError(''); setFeedback('') }}
          help="Chữ cái A–Z, số, dấu gạch ngang hoặc gạch dưới."
          error={error === 'WAREHOUSE_CODE_IN_USE' || error === 'WAREHOUSE_FIELDS_INVALID' ? messages[error] : undefined} />
        <div className="button-row">
          <Button type="submit" variant="primary" disabled={disabled || rows === null}>Lưu kho</Button>
          <Button disabled={disabled} onClick={() => reset()}>Nhập mới</Button>
        </div>
      </form>
      {error && <p role="alert">{messages[error] ?? 'Yêu cầu không hợp lệ.'}</p>}
      {feedback && <p role="status">{feedback}</p>}
      {pending && <section aria-label="Khôi phục yêu cầu" className="panel panel-content">
        <p>Yêu cầu chưa xác nhận: {pending.commandId}</p>
        <div className="button-row">
          <Button disabled={offline || busy} onClick={() => { void resolve(pending, true) }}>Tra cứu kết quả</Button>
          <Button disabled={offline || busy} onClick={() => { void resolve(pending, false) }}>Gửi lại yêu cầu gốc</Button>
        </div>
      </section>}
      {offline && <p role="status">Đang ngoại tuyến. Không ghi hoặc đọc danh mục kho khi mất kết nối.</p>}
    </section>
    <section className="panel panel-content" aria-labelledby="warehouse-list">
      <div className="panel-heading">
        <h2 id="warehouse-list">Danh sách kho</h2>
        <Button disabled={offline || busy} onClick={reload}>Tải lại</Button>
      </div>
      <Field label="Tìm kho" value={filter} disabled={offline}
        onChange={event => setFilter(event.currentTarget.value)} placeholder="Mã kho" />
      {!offline && loadError && <p role="alert">{loadError}</p>}
      {!offline && !loadError && rows === null && <p role="status">Đang tải danh mục…</p>}
      {!offline && rows !== null && <>
        <p role="status">{visible.length} / {rows.length} kho</p>
        <div className="app03-table-scroll">
          <table className="app03-handoff-table" aria-label="Danh sách kho">
            <thead><tr><th scope="col">Mã kho</th><th scope="col">Trạng thái</th><th scope="col">Thao tác</th></tr></thead>
            <tbody>{visible.map(row => <tr key={row.id}>
              <td data-label="Mã kho">{row.code}</td>
              <td data-label="Trạng thái">{row.isActive ? 'Đang hoạt động' : 'Chưa kích hoạt'}</td>
              <td data-label="Thao tác">{row.canEdit
                ? <Button disabled={disabled} aria-label={'Sửa kho ' + row.code} onClick={() => reset(row)}>Sửa</Button>
                : 'Chỉ đọc'}</td>
            </tr>)}</tbody>
          </table>
        </div>
        {visible.length === 0 && <p>Không tìm thấy kho.</p>}
      </>}
    </section>
  </>
}
