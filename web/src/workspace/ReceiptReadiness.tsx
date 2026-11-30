import { useEffect, useRef, useState, type FormEvent } from 'react'
import { Button, Field } from '../ui/controls'
import { forgetPending, pendingJson, rememberPending, requestSalesApi, type Identity } from '../sales/customer-api'

const api = '/api/synthetic/app03/goods-receipts'
type Sku = { id: string; code: string; name: string; baseUom: string }
type Warehouse = { id: string; code: string; version: string }
type Catalog = { skus: Sku[]; warehouses: Warehouse[] }
type Pending = { commandId: string; warehouseId: string; warehouseVersion: string; skuId: string; baseUom: string; step: string; confirmedEmpty: boolean }
type Pair = { warehouseId: string; skuId: string }
const uuid = /^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i
const messages: Record<string, string> = {
  READINESS_FIELDS_INVALID: 'Kiểm tra bước đơn vị và xác nhận kho/SKU thực sự trống.',
  READINESS_MASTER_NOT_FOUND: 'Không tìm thấy danh mục mới phù hợp trong tenant này.',
  STALE_VERSION: 'Danh mục đã thay đổi. Tải lại và chọn lại.',
  RECEIPT_PAIR_ALREADY_READY: 'Cặp này đã sẵn sàng nhập; không tạo tồn đầu lần nữa.',
  READINESS_STEP_CONFLICT: 'SKU đã có bước đơn vị khác.',
  READINESS_NOT_EMPTY: 'Có dữ liệu tồn hoặc cấu hình liên quan; không được mở tồn 0.',
  COMMAND_ID_INVALID: 'Mã yêu cầu không hợp lệ.',
  COMMAND_PAYLOAD_CONFLICT: 'Mã yêu cầu đã được sử dụng cho nội dung khác.',
}

function restore(key: string): Pending | null {
  try {
    const p = JSON.parse(pendingJson(key) ?? 'null') as Pending | null
    return p && uuid.test(p.commandId) && uuid.test(p.warehouseId) && uuid.test(p.skuId)
      && typeof p.baseUom === 'string' && typeof p.step === 'string'
      && /^[0-9a-f]{16}$/i.test(p.warehouseVersion) && p.confirmedEmpty === true ? p : null
  } catch { return null }
}

export function ReceiptReadiness({ token, identity, offline, disabled, readyPairs, refresh, onPrepared, onPendingChange }:
  { token: string; identity: Identity; offline: boolean; disabled: boolean; readyPairs: Pair[]; refresh: number; onPrepared: () => void; onPendingChange: (blocked: boolean) => void }) {
  const key = 'app03.receipt-readiness.pending.v1.' + JSON.stringify([identity.sessionId, identity.tenantId, identity.actorId])
  const [pending, setPending] = useState(() => restore(key))
  const [catalog, setCatalog] = useState<Catalog | null>(null)
  const [warehouseId, setWarehouseId] = useState('')
  const [skuId, setSkuId] = useState('')
  const [step, setStep] = useState('')
  const [confirmed, setConfirmed] = useState(false)
  const [busy, setBusy] = useState(false)
  const [message, setMessage] = useState('')
  const [error, setError] = useState('')
  const inFlight = useRef(false)
  useEffect(() => { onPendingChange(busy || pending !== null) }, [busy, pending, onPendingChange])
  useEffect(() => {
    let active = true
    setCatalog(null)
    if (!offline) {
      void requestSalesApi(api, token, '/readiness').then(async r => {
        if (!r.ok) throw new Error('Readiness unavailable')
        const data = await r.json() as Catalog
        if (!Array.isArray(data.skus) || !Array.isArray(data.warehouses)) throw new Error('Invalid catalog')
        if (active) setCatalog(data)
      }).catch(() => { if (active) setError('Không tải được danh mục chuẩn bị nhập.') })
    }
    return () => { active = false }
  }, [token, offline, refresh])
  const warehouse = catalog?.warehouses.find(w => w.id === warehouseId)
  const sku = catalog?.skus.find(s => s.id === skuId)
  const alreadyReady = readyPairs.some(p => p.warehouseId === warehouseId && p.skuId === skuId)
  const blocked = offline || disabled || busy || pending !== null || !catalog
  async function resolve(command: Pending) {
    if (offline || disabled || !navigator.onLine || inFlight.current) return
    inFlight.current = true; setBusy(true); setMessage(''); setError('')
    try {
      // Re-submit the exact persisted request (same actor/command/payload).
      // A bare command-ID lookup could refer to a different payload.
      const response = await requestSalesApi(api, token, '/readiness', JSON.stringify(command))
      if (![200, 400, 404, 409].includes(response.status)) throw new Error('Unknown result')
      const o = await response.json() as { httpStatus: number; code: string; id: string | null }
      const applied = o.httpStatus === 200 && o.code === 'APPLIED' && typeof o.id === 'string' && uuid.test(o.id)
      const rejected = o.httpStatus === 400 && ['READINESS_FIELDS_INVALID', 'COMMAND_ID_INVALID'].includes(o.code)
        || o.httpStatus === 404 && o.code === 'READINESS_MASTER_NOT_FOUND'
        || o.httpStatus === 409 && ['STALE_VERSION', 'RECEIPT_PAIR_ALREADY_READY', 'READINESS_STEP_CONFLICT',
          'READINESS_NOT_EMPTY', 'COMMAND_PAYLOAD_CONFLICT'].includes(o.code)
      if (response.status !== o.httpStatus || (!applied && !rejected)) throw new Error('Unknown outcome')
      forgetPending(key, command.commandId); setPending(null); setConfirmed(false)
      if (applied) { setMessage('Đã chuẩn bị tồn đầu 0/0. Cặp này chỉ được nhận hàng, chưa mở bán.'); setWarehouseId(''); setSkuId(''); setStep('') }
      else setError(messages[o.code])
      onPrepared()
    } catch { setMessage('Chưa rõ kết quả chuẩn bị. Chỉ gửi lại đúng yêu cầu gốc để xác nhận.') }
    finally { inFlight.current = false; setBusy(false) }
  }
  function submit(e: FormEvent<HTMLFormElement>) {
    e.preventDefault()
    if (blocked || !navigator.onLine || !warehouse || !sku || !confirmed || alreadyReady || inFlight.current) return
    const command = { commandId: crypto.randomUUID(), warehouseId, warehouseVersion: warehouse.version, skuId,
      baseUom: sku.baseUom, step, confirmedEmpty: true }
    rememberPending(key, command); setPending(command); void resolve(command)
  }
  return <section className="panel panel-content" aria-labelledby="receipt-readiness-title">
    <h3 id="receipt-readiness-title">Chuẩn bị danh mục tự tạo để nhập hàng</h3>
    <p>Chỉ kho và SKU tự tạo chưa kích hoạt. Chọn bước số lượng theo ĐVT cơ sở, quản lý lô/hạn dùng; không mở bán, phân bổ hoặc quota.</p>
    <form className="panel-content" onSubmit={submit}>
      <label>Kho tự tạo<select value={warehouseId} disabled={blocked} required onChange={e => { setWarehouseId(e.currentTarget.value); setConfirmed(false) }}>
        <option value="">Chọn kho</option>{catalog?.warehouses.map(w => <option key={w.id} value={w.id}>{w.code}</option>)}
      </select></label>
      <label>SKU tự tạo<select value={skuId} disabled={blocked} required onChange={e => { setSkuId(e.currentTarget.value); setConfirmed(false) }}>
        <option value="">Chọn SKU</option>{catalog?.skus.map(s => <option key={s.id} value={s.id}>{s.code} · {s.name}</option>)}
      </select></label>
      <p>ĐVT cơ sở: {sku?.baseUom ?? '—'} · Bắt buộc lô và hạn dùng</p>
      <Field label="Bước số lượng cơ sở" value={step} required inputMode="decimal" maxLength={19} disabled={blocked}
        onChange={e => { setStep(e.currentTarget.value); setConfirmed(false) }} />
      <label><input type="checkbox" checked={confirmed} disabled={blocked}
        onChange={e => setConfirmed(e.currentTarget.checked)} /> Xác nhận cặp kho/SKU thực sự trống, tồn đầu 0/0</label>
      {alreadyReady && <p role="status">Cặp này đã sẵn sàng nhập, không cần chuẩn bị lại.</p>}
      <Button type="submit" disabled={blocked || !warehouse || !sku || !confirmed || alreadyReady || !/^\d{1,15}(\.\d{1,3})?$/.test(step) || Number(step) <= 0}>Chuẩn bị nhận hàng</Button>
    </form>
    {pending && <section aria-label="Khôi phục chuẩn bị nhận hàng">
      <p>Yêu cầu chưa xác nhận: {pending.commandId}</p>
      <Button disabled={offline || disabled || busy} onClick={() => { void resolve(pending) }}>Gửi lại đúng yêu cầu chuẩn bị</Button>
    </section>}
    {error && <p role="alert">{error}</p>}{message && <p role="status">{message}</p>}
  </section>
}
