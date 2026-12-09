import { useEffect, useRef, useState, type FormEvent } from 'react'
import { Button, Field } from '../ui/controls'
import { requestSalesApi, type Identity } from '../sales/customer-api'

const api = '/api/synthetic/app02d3/case-work'
const uuid = /^[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12}$/i
type Kind = 'REPORT' | 'PROPOSE_RECOUNT' | 'APPROVE_RECOUNT'
type Original = { caseId: string; tripId: string; offerId: string; tripCode: string; offeredAmount: number;
  countedAmount: number; countedBy: string; evidenceRef: string; assignee: string; dueAt: string; acceptanceId?: string }
type Action = { actionId: string; commandId: string; actorId: string; kind: Kind; parentId: string | null;
  reason: string; evidenceRef: string; recordedAt: string }
type Recount = { approvalId:string; sourceId:string; countedAmount:number; countedBy:string; evidenceRef:string; recordedAt:string }
type Item = { original: Original; history: Action[]; recounts: Recount[]; state: string; canReport: boolean; canPropose: boolean; canApprove: boolean }
type Command = { commandId: string; tripId: string; caseId: string; kind: Kind; parentId: string | null;
  reason: string; evidenceRef: string }
type Outcome = { status: string; code: string; commandId: string; caseId: string; actionId: string | null }
const kindLabel: Record<Kind,string> = {
  REPORT: 'Bổ sung kết quả đối soát',
  PROPOSE_RECOUNT: 'Đề nghị kiểm đếm lại',
  APPROVE_RECOUNT: 'Duyệt đề nghị kiểm đếm lại',
}
const states: Record<string,string> = {
  OPEN: 'Đang mở', INVESTIGATED: 'Đã bổ sung đối soát', RECOUNT_PROPOSED: 'Chờ duyệt độc lập',
  RECOUNT_APPROVED_NOT_RECEIVED: 'Đã duyệt hướng kiểm đếm lại · Chưa nhận tiền',
  RECOUNT_MISMATCH: 'Kiểm đếm lại vẫn lệch · Cần đối soát tiếp', ACCEPTED: 'Đã nhận tiền',
}
const money = new Intl.NumberFormat('vi-VN', { maximumFractionDigits: 4 })
const instant = new Intl.DateTimeFormat('vi-VN',{ dateStyle:'short',timeStyle:'short',timeZone:'Asia/Bangkok' })
function valid(c: Command) {
  return !!c && uuid.test(c.commandId) && uuid.test(c.tripId) && uuid.test(c.caseId)
    && Object.hasOwn(kindLabel,c.kind) && (c.kind === 'REPORT' ? c.parentId === null : !!c.parentId && uuid.test(c.parentId))
    && typeof c.reason === 'string' && c.reason.length > 0 && c.reason.length <= 512
    && typeof c.evidenceRef === 'string' && c.evidenceRef.length > 0 && c.evidenceRef.length <= 256
    && Object.keys(c).sort().join(',') === 'caseId,commandId,evidenceRef,kind,parentId,reason,tripId'
}
function journal(key: string): { original: Command | null; invalid: boolean } {
  try {
    const raw = localStorage.getItem(key)
    if (raw === null) return { original:null,invalid:false }
    const c = JSON.parse(raw) as Command
    return valid(c) ? { original:c,invalid:false } : { original:null,invalid:true }
  } catch { return { original:null,invalid:true } }
}

export function W3CCaseWork({ token, identity, offline }: { token:string;identity:Identity;offline:boolean }) {
  const key = 'app03.w3c.work.v1.' + JSON.stringify([identity.sessionId,identity.tenantId,identity.actorId])
  const [revision,setRevision] = useState(0)
  const [items,setItems] = useState<Item[] | null>(null)
  const [error,setError] = useState(false)
  const [notice,setNotice] = useState('')
  const [busy,setBusy] = useState(false)
  const inFlight = useRef(false)
  const [stored,setStored] = useState(()=>journal(key))
  function refresh() { setStored(journal(key));setItems(null);setRevision(n=>n+1) }
  useEffect(()=>{
    function change(e: StorageEvent) { if (e.key===key || e.key===null) { setStored(journal(key));setItems(null);setRevision(n=>n+1) } }
    window.addEventListener('storage',change)
    return ()=>window.removeEventListener('storage',change)
  },[key])
  useEffect(()=>{
    let current=true
    if (offline) return
    void requestSalesApi(api,token,'').then(async r=>{
      if (!r.ok) throw new Error('scope')
      const data=await r.json() as Item[]
      if(current){setItems(data);setError(false)}
    }).catch(()=>{if(current){setItems(null);setError(true)}})
    return ()=>{current=false}
  },[token,revision,offline])
  async function resolve(command:Command,lookup:boolean,fresh:boolean) {
    if (offline || !navigator.onLine || inFlight.current || !navigator.locks) return
    inFlight.current=true;setBusy(true);setNotice('')
    try {
      await navigator.locks.request(key,{ifAvailable:true},async lock=>{
        if (!lock) {setNotice('Cửa sổ khác đang xử lý yêu cầu.');return}
        const current=journal(key)
        if (current.invalid || !valid(command) || (fresh ? !!current.original :
          !current.original || JSON.stringify(current.original)!==JSON.stringify(command))) {
          setNotice('Không xác minh được yêu cầu gốc.');return
        }
        const body=JSON.stringify(command)
        if(fresh){localStorage.setItem(key,body);if(localStorage.getItem(key)!==body)throw new Error('journal');setStored(journal(key))}
        const path=lookup?'/'+command.tripId+'/'+command.caseId+'/commands/'+command.commandId:'/actions'
        const r=await requestSalesApi(api,token,path,lookup?undefined:body)
        if(lookup && r.status===404){setNotice('Chưa có kết quả. Có thể gửi lại đúng yêu cầu gốc.');return}
        if(!r.ok && r.status!==409)throw new Error('scope')
        const result=await r.json() as Outcome
        if(result.commandId!==command.commandId || result.caseId!==command.caseId)throw new Error('identity')
        if(result.status==='CONFLICT'){setNotice('Mã lệnh đã dùng với nội dung khác. Giữ yêu cầu gốc để tra cứu.');return}
        if(!(result.status==='APPLIED' && result.code===command.kind && result.actionId && uuid.test(result.actionId))
          && !(result.status==='REJECTED' && !lookup && result.code.startsWith('W3C_WORK_')))throw new Error('outcome')
        if(localStorage.getItem(key)!==body)throw new Error('journal drift')
        localStorage.removeItem(key)
        if(localStorage.getItem(key)!==null)throw new Error('journal retained')
        setNotice(result.status==='APPLIED'?'Đã ghi hồ sơ đối soát. Không phát sinh nhập quỹ.':'Yêu cầu bị từ chối: '+result.code)
        refresh()
      })
    } catch {setNotice('Chưa xác định kết quả hoặc quyền đã thay đổi. Giữ nguyên yêu cầu gốc.')}
    finally {inFlight.current=false;setBusy(false);setStored(journal(key))}
  }
  function submit(e:FormEvent<HTMLFormElement>,item:Item,kind:Kind) {
    e.preventDefault()
    if (!items || stored.original || stored.invalid || busy || offline) return
    const f=new FormData(e.currentTarget)
    const c:Command={commandId:crypto.randomUUID(),tripId:item.original.tripId,caseId:item.original.caseId,
      kind,parentId:kind==='REPORT'?null:item.history.at(-1)?.actionId??null,
      reason:String(f.get('reason')??'').trim(),evidenceRef:String(f.get('evidenceRef')??'').trim()}
    if(valid(c)) void resolve(c,false,true)
  }
  const blocked=offline || busy || !!stored.original || stored.invalid || !navigator.locks
  return <div className="sales-pane trip-close">
    <h2>Xử lý chênh lệch nộp tiền</h2>
    <p>Đối soát và duyệt hướng kiểm đếm lại không phải là xác nhận đã nhận tiền. Hồ sơ gốc và số dư được giữ nguyên.</p>
    {offline && <p role="status">Kết nối lại để đọc và xử lý hồ sơ.</p>}
    {!offline && <Button disabled={busy} onClick={refresh}>Tải lại hồ sơ</Button>}
    {(stored.invalid || !navigator.locks) && <p role="alert">Không xác minh được lưu trữ hoặc khóa trình duyệt. Đã chặn ghi.</p>}
    {stored.original && <section className="panel panel-content" aria-label="Khôi phục lệnh xử lý chênh lệch">
      <p>Mã lệnh {stored.original.commandId}</p>
      <Button disabled={offline||busy} onClick={()=>void resolve(stored.original!,true,false)}>Tra cứu yêu cầu</Button>
      <Button disabled={offline||busy} onClick={()=>void resolve(stored.original!,false,false)}>Gửi lại cùng yêu cầu</Button>
    </section>}
    {notice && <p role="status">{notice}</p>}
    {!offline && (error?<p role="alert">Không đọc được hồ sơ theo quyền hiện hành.</p>:items===null?<p role="status">Đang tải hồ sơ…</p>:
      items.length===0?<p>Không có CASE trong phạm vi được phân công.</p>:items.map(item=>{
        const c=item.original
        return <section className="panel panel-content" key={c.caseId} aria-label={'CASE '+c.caseId}>
          <h3>{c.tripCode} · {states[item.state]??item.state}</h3>
          <p>Mã CASE {c.caseId} · Đề nghị {c.offerId}</p>
          <p>Đề nghị {money.format(c.offeredAmount)} VND · Thực đếm {money.format(c.countedAmount)} VND</p>
          <p>Người kiểm đếm {c.countedBy} · Bằng chứng {c.evidenceRef}</p>
          <p>Người phụ trách {c.assignee} · Hạn {instant.format(new Date(c.dueAt))}</p>
          {c.offeredAmount%1!==0 && <p>Đề nghị không phải VND nguyên. Không được làm tròn hoặc ghi nhận thiếu/thừa.</p>}
          <ol className="c1-rows">{item.history.map(a=><li key={a.actionId}>
            <strong>{kindLabel[a.kind]}</strong> · {a.actorId} · {instant.format(new Date(a.recordedAt))}
            <p>{a.reason} · Bằng chứng {a.evidenceRef}</p><p>Mã sự kiện {a.actionId}</p>
          </li>)}</ol>
          <ul className="c1-rows">{item.recounts.map(r=><li key={r.sourceId}>
            Kiểm đếm lại {money.format(r.countedAmount)} VND · {r.countedBy} · {instant.format(new Date(r.recordedAt))}
            <p>Bằng chứng {r.evidenceRef} · Nguồn {r.sourceId} · Duyệt {r.approvalId}</p>
          </li>)}</ul>
          {(['REPORT','PROPOSE_RECOUNT','APPROVE_RECOUNT'] as Kind[]).filter(k=>
            k==='REPORT'?item.canReport:k==='PROPOSE_RECOUNT'?item.canPropose:item.canApprove).map(k=>
            <form key={k+':'+(item.history.at(-1)?.actionId??'new')} onSubmit={e=>submit(e,item,k)}>
              <fieldset disabled={blocked} className="sales-filter">
                <Field name="reason" label="Kết quả và lý do" required maxLength={512} />
                <Field name="evidenceRef" label="Bằng chứng xử lý" required maxLength={256} />
                <Button variant="primary" type="submit">{kindLabel[k]}</Button>
              </fieldset>
            </form>)}
        </section>
      }))}
  </div>
}
