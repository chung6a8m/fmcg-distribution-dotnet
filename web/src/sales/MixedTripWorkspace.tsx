import { useCallback, useEffect, useRef, useState, useSyncExternalStore, type FormEvent } from 'react'
import { Button, Field, ThemeSelect } from '../ui/controls'
import { forgetPending, HttpError, pendingJson, rememberPending, requestSalesApi, type Identity } from './customer-api'
import './customers.css'

const api = '/api/synthetic/app02d3'
type Role = 'sales' | 'cashier' | 'warehouse'
type Kind = 'offer' | 'accept' | 'unload' | 'discrepancy' | 'recount'
type Trip = { tripId: string; label: string; pendingOfferAmount?: number }
type Session = { identity: Identity & { roles: Role[] }; token: string; trips: Trip[] }
type SharedSession = Omit<Session, 'trips'>
type Discrepancy = { caseId: string; offerId: string; offeredAmount: number; countedAmount: number;
  difference: number; countedBy: string; evidenceRef: string; assignee: string; dueAt: string; recordedAt: string;
  recountApprovalId?: string | null; latestRecount?: { countedAmount: number; countedBy: string; evidenceRef: string; sourceId: string } | null }
type Report = Trip & {
  tripStatus: string; custody: number; fund: number; arA: number; arB: number
  mainQty: number; mainCost: number; tripQty: number; tripCost: number; aHold: number; bQuota: number
  soldQty: number; cogs: number; customerCredit: number; advance: number; totalAllocated: number; asOfUtc: string
  pendingOfferId?: string | null; pendingOfferAmount?: number | null
  canOffer: boolean; canAccept: boolean; canUnload: boolean; canZeroHandoff?: boolean
  cashDiscrepancyEnabled?: boolean; cashDiscrepancy?: Discrepancy | null; cashDiscrepancyAssignees?: string[]
}
type Base = { producerId: string; commandId: string; sourceNumber: string; tripId: string }
type DiscrepancyCommand = Base & { kind: 'discrepancy'; offerId: string; expectedOfferedAmount: number;
  countedAmount: number; currency: 'VND'; counted: true; evidenceRef: string; assignee: string; dueAt: string }
type CashCountCommand = Base & { kind: 'accept'; offerId: string; countedAmount: number }
type RecountCommand = Base & { kind: 'recount'; offerId: string; caseId: string; approvalId: string;
  expectedOfferedAmount: number; countedAmount: number; currency: 'VND'; counted: true; evidenceRef: string }
type W3COriginal = DiscrepancyCommand | CashCountCommand | RecountCommand
type Command =
  | (Base & { kind: 'offer'; offeredAmount: number })
  | (Base & { kind: 'accept'; offerId: string; countEvidenceRef: string })
  | CashCountCommand
  | (Base & { kind: 'unload' })
  | DiscrepancyCommand
  | RecountCommand
type Outcome = { status: string; outcomeCode?: string; reasonCode?: string | null; sourceId?: string | null }

const disposition: Record<Kind, string> = {
  offer: 'Đã gửi đề nghị nộp tiền.',
  accept: 'Đã ghi nhận thủ quỹ nhận tiền.',
  unload: 'Đã trả hàng tồn xe về kho.',
  discrepancy: 'Đã lập hồ sơ chênh lệch. Chưa ghi nhận nhập quỹ.',
  recount: 'Đã ghi kết quả kiểm đếm lại.',
}
const rejection: Record<string, string> = {
  CASH_HANDOVER_PENDING: 'Đề nghị nộp tiền đang chờ thủ quỹ nhận.',
  LOT_REMAINDER_SOURCE_DRIFT: 'Số lượng theo lô không khớp nguồn nạp và nguồn giao.',
  CUSTODY_INSUFFICIENT: 'Số tiền đề nghị vượt số tiền thực giữ.',
  CUSTODY_NOT_SETTLED: 'Còn tiền chưa nộp quỹ.',
  CASHIER_COUNT_NOT_VERIFIED: 'Chứng cứ kiểm đếm chưa khớp đề nghị.',
  CASH_HANDOVER_DISCREPANCY_OPEN: 'Đề nghị có hồ sơ chênh lệch chưa xử lý. Không được nhập quỹ.',
  W3C_DISCREPANCY_INPUT_INVALID: 'Kiểm tra số tiền, xác nhận đếm, bằng chứng và hạn xử lý.',
  W3C_ASSIGNEE_NOT_IN_SCOPE: 'Người phụ trách không còn được phân công.',
  W3C_OFFER_AMOUNT_CHANGED: 'Đề nghị đã thay đổi. Tải lại số liệu.',
  W3C_RECOUNT_INPUT_INVALID: 'Kiểm tra số tiền và bằng chứng kiểm đếm lại.',
  W3C_RECOUNT_APPROVAL_OR_EVIDENCE_INVALID: 'Phê duyệt đã thay đổi, không còn hiệu lực hoặc bằng chứng bị trùng.',
  W3C_DUE_AT_INVALID: 'Hạn xử lý phải sau thời điểm nghiệp vụ.',
  CASHIER_MUST_BE_INDEPENDENT: 'Cần thủ quỹ độc lập với người gửi đề nghị.',
  OFFER_ALREADY_ACCEPTED: 'Đề nghị đã được nhận.',
  TRIP_ALREADY_UNLOADED: 'Chuyến đã trả hàng tồn xe.',
  TRIP_NOT_ELIGIBLE: 'Chuyến hiện không cho phép thao tác này.',
}
const tripStatus: Record<string, string> = {
  PREPARED: 'Đã chuẩn bị', IN_PROGRESS: 'Đang thực hiện', RECONCILING: 'Đang đối soát',
  CLOSED: 'Đã đóng', CLOSED_WITH_OPEN_CASES: 'Đã đóng, còn hồ sơ xử lý',
}
const amount = new Intl.NumberFormat('vi-VN', { maximumFractionDigits: 4 })
const instant = new Intl.DateTimeFormat('vi-VN', {
  dateStyle: 'short', timeStyle: 'short', timeZone: 'Asia/Bangkok',
})
const uuid = /^[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12}$/i

function watchOnline(update: () => void) {
  window.addEventListener('online', update)
  window.addEventListener('offline', update)
  return () => {
    window.removeEventListener('online', update)
    window.removeEventListener('offline', update)
  }
}

function pendingKey(identity: Identity) {
  return 'app02d3.pending.v1.' + JSON.stringify([identity.sessionId, identity.tenantId, identity.actorId])
}

const w3cKey = (identity: Identity) =>
  'app03.w3c.original.v1.' + JSON.stringify([identity.sessionId, identity.tenantId, identity.actorId])
const wholeVnd = (n: unknown): n is number => typeof n === 'number' && Number.isSafeInteger(n)
  && n >= 0 && n <= 999_999_999_999_999
// The expected amount is the immutable D3 offer, not a physical count.
// D3 supports decimal(19,4); never round an existing fractional offer to create a CASE.
const validOfferedAmount = (n: unknown): n is number => typeof n === 'number' && Number.isFinite(n)
  && n > 0 && n <= 999_999_999_999_999
function validW3COriginal(c: Command, identity: Identity): c is W3COriginal {
  if (!c || (c.kind !== 'discrepancy' && c.kind !== 'recount' && !(c.kind === 'accept' && 'countedAmount' in c))) return false
  if (c.producerId !== identity.actorId || !uuid.test(c.commandId) || !uuid.test(c.sourceNumber)
    || !uuid.test(c.tripId) || !uuid.test(c.offerId) || !wholeVnd(c.countedAmount)) return false
  const keys = Object.keys(c).sort().join(',')
  if (c.kind === 'accept') return c.countedAmount > 0
    && keys === 'commandId,countedAmount,kind,offerId,producerId,sourceNumber,tripId'
  if (c.kind === 'recount') return keys === 'approvalId,caseId,commandId,counted,countedAmount,currency,evidenceRef,expectedOfferedAmount,kind,offerId,producerId,sourceNumber,tripId'
    && uuid.test(c.approvalId) && uuid.test(c.caseId) && wholeVnd(c.expectedOfferedAmount) && c.expectedOfferedAmount > 0
    && c.currency === 'VND' && c.counted === true && typeof c.evidenceRef === 'string'
    && c.evidenceRef === c.evidenceRef.trim() && c.evidenceRef.length > 0 && c.evidenceRef.length <= 256
  return keys === 'assignee,commandId,counted,countedAmount,currency,dueAt,evidenceRef,expectedOfferedAmount,kind,offerId,producerId,sourceNumber,tripId'
    && validOfferedAmount(c.expectedOfferedAmount)
    && c.countedAmount !== c.expectedOfferedAmount && c.currency === 'VND' && c.counted === true
    && typeof c.evidenceRef === 'string' && c.evidenceRef === c.evidenceRef.trim()
    && c.evidenceRef.length > 0 && c.evidenceRef.length <= 256
    && typeof c.assignee === 'string' && c.assignee.length > 0 && c.assignee.length <= 128
    && typeof c.dueAt === 'string' && Number.isFinite(Date.parse(c.dueAt))
}
function w3cJournal(identity: Identity): { original: W3COriginal | null; invalid: boolean } {
  try {
    const raw = localStorage.getItem(w3cKey(identity))
    if (raw === null) return { original: null, invalid: false }
    const command = JSON.parse(raw) as Command
    return validW3COriginal(command, identity)
      ? { original: command, invalid: false } : { original: null, invalid: true }
  } catch { return { original: null, invalid: true } }
}

function restore(identity: Identity): Command | null {
  try {
    const saved = pendingJson(pendingKey(identity))
    if (!saved) return null
    const command = JSON.parse(saved) as Command
    if (command.producerId !== identity.actorId || !uuid.test(command.commandId)
      || !uuid.test(command.sourceNumber) || !uuid.test(command.tripId)) return null
    switch (command.kind) {
      case 'offer': return Number.isFinite(command.offeredAmount) && command.offeredAmount > 0 ? command : null
      case 'accept': return uuid.test(command.offerId) && ('countedAmount' in command
        ? Number.isFinite(command.countedAmount) && command.countedAmount > 0
        : typeof command.countEvidenceRef === 'string' && command.countEvidenceRef.length > 0
          && command.countEvidenceRef.length <= 128) ? command : null
      case 'unload': return command
      default: return null
    }
  } catch { return null }
}

async function read<T>(token: string, path: string): Promise<T> {
  const response = await requestSalesApi(api, token, path)
  if (!response.ok) throw new HttpError(response.status)
  return response.json() as Promise<T>
}

function failure(error: unknown, unknown: boolean) {
  if (error instanceof HttpError) {
    if (error.status === 401) return 'Phiên DEV đã hết hạn hoặc mã truy cập không hợp lệ.'
    if (error.status === 403) return 'Quyền đã thay đổi hoặc bạn không được phân công cho chuyến này.'
    if (!unknown && error.status === 404) return 'Chuyến không còn khả dụng trong phiên DEV này.'
  }
  return unknown ? 'Chưa rõ kết quả. Tra cứu trước khi tạo yêu cầu khác.' : 'Không tải được dữ liệu chuyến.'
}

export function MixedTripWorkspace({ workspaceSession, startTrip, onTripChange }: {
  workspaceSession?: SharedSession; startTrip?: string; onTripChange?: (id: string) => void
} = {}) {
  const integrated = !!workspaceSession
  const [session, setSession] = useState<Session | null>(null)
  const [trip, setTrip] = useState('')
  const [report, setReport] = useState<Report | null>(null)
  const [pending, setPending] = useState<Command | null>(() =>
    workspaceSession ? restore(workspaceSession.identity) : null)
  const [busy, setBusy] = useState(false)
  const [source, setSource] = useState('')
  const [notice, setNotice] = useState('')
  const active = useRef(false)
  const [reload, setReload] = useState(0)
  const entryTrip = useRef((workspaceSession ? w3cJournal(workspaceSession.identity).original?.tripId : undefined)
    ?? pending?.tripId ?? startTrip)
  const reportRequest = useRef(0)
  const validatedReport = useRef<{ request: number; data: Report | null } | null>(null)
  const [queueState, setQueueState] = useState<'loading' | 'ready' | 'invalid'>('loading')
  const [queueNotice, setQueueNotice] = useState('')
  const online = useSyncExternalStore(watchOnline, () => navigator.onLine)
  const blocked = busy || !online
  const selectingBlocked = blocked || (integrated && queueState !== 'ready')
  const journalIdentity = workspaceSession?.identity ?? session?.identity
  const journalKey = journalIdentity ? w3cKey(journalIdentity) : null
  const [, setJournalRevision] = useState(0)
  const w3cState = journalIdentity ? w3cJournal(journalIdentity) : { original: null, invalid: false }
  const w3cScoped = report?.cashDiscrepancyEnabled === true || !!w3cState.original
  const w3cBlocked = (w3cState.invalid && (w3cScoped || (integrated && journalIdentity?.roles.includes('cashier'))))
    || (w3cScoped && !navigator.locks)
  const recovery = w3cState.original ?? pending
  const writesBlocked = selectingBlocked || recovery !== null || !!w3cBlocked

  const refreshQueue = useCallback(() => {
    reportRequest.current++
    setQueueState('loading')
    setQueueNotice('')
    setReload(value => value + 1)
  }, [])

  useEffect(() => {
    if (integrated) return watchOnline(refreshQueue)
  }, [integrated, refreshQueue])

  // localStorage is the shared source of truth for W3C recovery. A tab
  // that was already open must acquire and release the same recovery UI.
  useEffect(() => {
    if (!journalKey) return
    const changed = (event: StorageEvent) => {
      if (event.key !== journalKey && event.key !== null) return
      setJournalRevision(value => value + 1)
      if (integrated) refreshQueue()
    }
    window.addEventListener('storage', changed)
    return () => window.removeEventListener('storage', changed)
  }, [journalKey, integrated, refreshQueue])

  useEffect(() => {
    if (!workspaceSession || !online) return
    const currentSession = workspaceSession
    const request = ++reportRequest.current
    const current = () => request === reportRequest.current && navigator.onLine

    async function load() {
      const trips = await read<Trip[]>(currentSession.token, '/trips')
      if (!current()) return
      const requested = entryTrip.current
      const selection = requested === undefined ? trips[0] : trips.find(item => item.tripId === requested)
      const next = selection
        ? await read<Report>(currentSession.token, '/trips/' + encodeURIComponent(selection.tripId))
        : null
      if (!current()) return
      if (next && next.tripId !== selection?.tripId) throw new Error('Unexpected trip report')

      if (selection) entryTrip.current = selection.tripId
      setSession({ ...currentSession, trips })
      setTrip(selection?.tripId ?? '')
      setReport(next)
      validatedReport.current = { request, data: next }
      setQueueState('ready')
      setQueueNotice(trips.length ? '' : 'Phiên này chưa được phân công chuyến.')
    }

    void load().catch(error => {
      if (!current()) return
      setQueueState('invalid')
      setQueueNotice(failure(error, false))
    })
    return () => {
      if (request === reportRequest.current) reportRequest.current++
    }
  }, [workspaceSession, online, reload])

  async function work(operation: () => Promise<void>) {
    if (active.current || !navigator.onLine) return
    active.current = true
    setBusy(true)
    try { await operation() }
    catch (error) { setNotice(failure(error, false)) }
    finally {
      setBusy(false)
      active.current = false
    }
  }

  async function showTrip(current: Session, id: string) {
    const request = ++reportRequest.current
    setTrip(id)
    setReport(null)
    if (id) {
      const next = await read<Report>(current.token, '/trips/' + encodeURIComponent(id))
      if (request !== reportRequest.current) return
      if (next.tripId !== id) throw new Error('Unexpected trip report')
      validatedReport.current = { request, data: next }
      setReport(next)
      setSession(previous => previous && { ...previous, trips: previous.trips.map(item =>
        item.tripId === id ? { ...item, pendingOfferAmount: next.pendingOfferAmount ?? undefined } : item) })
    }
  }

  function chooseTrip(id: string) {
    if (!session || selectingBlocked) return
    setSource('')
    setNotice('')
    entryTrip.current = id
    onTripChange?.(id)
    void work(() => showTrip(session, id))
  }

  function connect(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    const token = String(new FormData(event.currentTarget).get('token') ?? '').trim()
    event.currentTarget.reset()
    void work(async () => {
      const [identity, trips] = await Promise.all([
        read<Session['identity']>(token, '/session'), read<Trip[]>(token, '/trips'),
      ])
      const next = { identity, token, trips }
      const saved = restore(identity)
      setSession(next)
      setPending(saved)
      setSource('')
      setNotice(trips.length ? '' : 'Phiên này chưa được phân công chuyến.')
      const recoverTrip = w3cJournal(identity).original?.tripId ?? saved?.tripId
      await showTrip(next, trips.find(item => item.tripId === recoverTrip)?.tripId ?? trips[0]?.tripId ?? '')
    })
  }

  function resolve(command: Command, lookup: boolean, fresh = false, shared = false) {
    const current = workspaceSession ?? session
    if (!current) return
    const { token, identity } = current
    void work(async () => {
      const send = async () => {
      const stored = w3cJournal(identity)
      if (shared) {
        if (stored.invalid || !validW3COriginal(command, identity)
          || (fresh ? !!stored.original || !!pendingJson(pendingKey(identity))
            : !stored.original || JSON.stringify(stored.original) !== JSON.stringify(command))) {
          setJournalRevision(value => value + 1)
          setNotice('Không thể xác minh yêu cầu kiểm đếm gốc. Giữ nguyên dữ liệu đã lưu.')
          return
        }
        if (fresh && !lookup) {
          localStorage.setItem(w3cKey(identity), JSON.stringify(command))
          if (localStorage.getItem(w3cKey(identity)) !== JSON.stringify(command)) throw new Error('W3C journal readback')
          setJournalRevision(value => value + 1)
        }
      } else {
        // An unresolved shared count must not be bypassed by a legacy action
        // or a stale tab. The legacy journal is unchanged for other profiles.
        if (stored.original || (stored.invalid && (report?.cashDiscrepancyEnabled
          || (integrated && identity.roles.includes('cashier'))))) {
          setJournalRevision(value => value + 1)
          setNotice('Tra cứu yêu cầu kiểm đếm đã lưu trước.'); return
        }
        if (!lookup) {
          rememberPending(pendingKey(identity), command)
          setPending(command)
        }
      }
      setSource('')
      try {
        const { kind, ...body } = command
        const path = lookup
          ? ['/trips', encodeURIComponent(command.tripId), 'commands', encodeURIComponent(command.producerId), encodeURIComponent(command.commandId)].join('/')
          : '/' + kind
        const response = await requestSalesApi(api, token, path, lookup ? undefined : JSON.stringify(body))
        if (lookup && response.status === 404) {
          setNotice('Chưa có kết quả. Có thể gửi lại đúng yêu cầu đã lưu.')
          return
        }
        if (!response.ok && response.status !== 409) throw new HttpError(response.status)
        const result = await response.json() as Outcome
        if (result.status === 'CONFLICT') {
          setNotice('Mã yêu cầu đã được dùng với nội dung khác. Hãy tra cứu kết quả.')
          return
        }
        if (result.status !== 'REJECTED' && !(result.status === 'APPLIED' && result.sourceId))
          throw new Error('Missing durable command outcome')
        if (shared) {
          const expected = command.kind === 'discrepancy' ? 'CASH_HANDOVER_DISCREPANCY_RECORDED'
            : command.kind === 'recount' && command.countedAmount !== command.expectedOfferedAmount
              ? 'CASH_HANDOVER_RECOUNT_MISMATCH_RECORDED' : 'CASH_HANDOVER_ACCEPTED'
          if (result.status === 'APPLIED' && result.outcomeCode !== expected)
            throw new Error('Unexpected W3C outcome')
          if (localStorage.getItem(w3cKey(identity)) !== JSON.stringify(command)) throw new Error('W3C original changed')
          localStorage.removeItem(w3cKey(identity))
          if (localStorage.getItem(w3cKey(identity)) !== null) throw new Error('W3C journal not cleared')
          setJournalRevision(value => value + 1)
        } else {
          forgetPending(pendingKey(identity), command.commandId)
          setPending(null)
        }
        const message = result.status === 'APPLIED'
          ? result.outcomeCode === 'TRIP_HANDOFF_RECONCILING' ? 'Đã ghi bàn giao chuyến để đối soát.'
            : result.outcomeCode === 'CASH_HANDOVER_RECOUNT_MISMATCH_RECORDED' ? 'Vẫn chênh lệch. Đã lưu bằng chứng mới, chưa nhập quỹ.'
            : command.kind === 'recount' ? 'Đã kiểm đếm khớp và ghi nhận nhập quỹ.' : disposition[command.kind]
          : rejection[result.reasonCode ?? ''] ?? 'Yêu cầu bị từ chối' + (result.reasonCode ? ' · ' + result.reasonCode : '.')
        if (result.sourceId) setSource(result.sourceId)
        if (integrated) {
          refreshQueue()
          setNotice(message)
        } else if (session) {
          try {
            await showTrip(session, command.tripId)
            setNotice(message)
          } catch { setNotice(message + ' Hãy tải lại số liệu chuyến.') }
        }
      } catch (error) {
        if (!shared && fresh && error instanceof HttpError && [401, 403].includes(error.status)) {
          forgetPending(pendingKey(identity), command.commandId)
          setPending(null)
        }
        setNotice(failure(error, true))
      }
      }
      if (shared || report?.cashDiscrepancyEnabled || w3cJournal(identity).original) {
        if (!navigator.locks) { setNotice('Không thể khóa yêu cầu gốc trên trình duyệt này.'); return }
        await navigator.locks.request(w3cKey(identity), { ifAvailable: true }, async lock => {
          if (!lock) { setNotice('Một cửa sổ khác đang xử lý yêu cầu gốc.'); return }
          await send()
        })
      } else await send()
    })
  }

  function submit(event: FormEvent<HTMLFormElement>, kind: Exclude<Kind, 'discrepancy'>) {
    event.preventDefault()
    if (!session || !report || report.tripId !== trip || writesBlocked || active.current || !navigator.onLine ||
        (integrated && (validatedReport.current?.request !== reportRequest.current ||
          validatedReport.current.data !== report))) return
    const base = {
      producerId: session.identity.actorId, commandId: crypto.randomUUID(),
      sourceNumber: crypto.randomUUID(), tripId: report.tripId,
    }
    const form = new FormData(event.currentTarget)
    if (kind === 'offer') {
      const value = String(form.get('offeredAmount') ?? '').trim()
      const offeredAmount = Number(value)
      if (!/^\d+(?:\.\d{1,4})?$/.test(value) || !Number.isFinite(offeredAmount) || offeredAmount <= 0) {
        setNotice('Nhập số tiền dương với tối đa bốn chữ số thập phân.')
        return
      }
      resolve({ ...base, kind, offeredAmount }, false, true)
    } else if (kind === 'recount') {
      const c = report.cashDiscrepancy
      const raw = String(form.get('countedAmount') ?? '')
      const countedAmount = Number(raw)
      const evidenceRef = String(form.get('evidenceRef') ?? '').trim()
      if (!c?.recountApprovalId || c.offerId !== report.pendingOfferId || !wholeVnd(c.offeredAmount)
        || !/^\d+$/.test(raw) || !wholeVnd(countedAmount) || form.get('counted') !== 'on'
        || !evidenceRef || evidenceRef.length > 256 || evidenceRef === c.evidenceRef) {
        setNotice('Cần kiểm đếm thực tế và bằng chứng mới.'); return
      }
      resolve({ ...base, kind, offerId: c.offerId, caseId: c.caseId, approvalId: c.recountApprovalId,
        expectedOfferedAmount: c.offeredAmount, countedAmount, currency: 'VND', counted: true, evidenceRef }, false, true, true)
    } else if (kind === 'accept') {
      if (!report.pendingOfferId) return
      if (integrated) {
        const rawCount = String(form.get('countedAmount') ?? '')
        const countedAmount = Number(rawCount)
        if (report.cashDiscrepancyEnabled) {
          if (!/^\d+$/.test(rawCount) || !wholeVnd(countedAmount) || form.get('counted') !== 'on'
            || !validOfferedAmount(report.pendingOfferAmount)) {
            setNotice('Nhập số VND nguyên, không âm và xác nhận đã kiểm đếm.'); return
          }
          if (countedAmount !== report.pendingOfferAmount) {
            const evidenceRef = String(form.get('evidenceRef') ?? '').trim()
            const assignee = String(form.get('assignee') ?? '')
            const due = new Date(String(form.get('dueAt') ?? ''))
            if (!evidenceRef || evidenceRef.length > 256 || !report.cashDiscrepancyAssignees?.includes(assignee)
              || !Number.isFinite(due.getTime()) || due.getTime() <= Date.parse(report.asOfUtc)) {
              setNotice('Cần bằng chứng kiểm đếm, người phụ trách và hạn xử lý sau thời điểm nghiệp vụ.'); return
            }
            resolve({ ...base, kind: 'discrepancy', offerId: report.pendingOfferId,
              expectedOfferedAmount: report.pendingOfferAmount, countedAmount, counted: true,
              currency: 'VND', evidenceRef, assignee, dueAt: due.toISOString() }, false, true, true)
            return
          }
        }
        if (!Number.isFinite(countedAmount) || countedAmount <= 0) return
        resolve({ ...base, kind, offerId: report.pendingOfferId, countedAmount }, false, true, report.cashDiscrepancyEnabled === true)
      } else {
        const countEvidenceRef = String(form.get('countEvidenceRef') ?? '').trim()
        if (!countEvidenceRef || countEvidenceRef.length > 128) return
        resolve({ ...base, kind, offerId: report.pendingOfferId, countEvidenceRef }, false, true)
      }
    } else resolve({ ...base, kind }, false, true)
  }

  const canPost = report?.tripId === trip &&
    (report?.tripStatus === 'PREPARED' || report?.tripStatus === 'IN_PROGRESS')
  const carryStock = !integrated || !!report?.tripQty || !!report?.bQuota
  const Container = integrated ? 'div' : 'main'
  const money = (value: number) => amount.format(value) + (integrated ? ' VND' : '')
  return <Container className={integrated ? undefined : 'page c1-page'}>
    {integrated ? <h2>Đối soát chuyến và nộp tiền</h2> : <header className="page-heading c1-header">
      <div><h1>Đối soát chuyến Mixed</h1><p>Windows LocalDB · DEV</p></div>
      <div className="button-row"><ThemeSelect /><a className="page-link" href="/sales">Workspace Sales</a></div>
    </header>}
    {!session ? integrated ? <Button disabled={blocked || queueState === 'loading'} onClick={refreshQueue}>Tải lại danh sách chuyến</Button> : <form className="panel panel-content sales-filter" onSubmit={connect}>
      <Field name="token" label="Mã truy cập DEV" type="password" autoComplete="off" required />
      <Button type="submit" variant="primary" disabled={blocked}>Kết nối</Button>
    </form> : <section className="panel panel-content" aria-label="Chuyến được phân công">
      {integrated && session.identity.roles.includes('cashier') && <ul className="c1-rows">
        {session.trips.filter(item => item.pendingOfferAmount).map(item => <li key={item.tripId}>
          <span>{item.label} · Chờ nhận {money(item.pendingOfferAmount!)}</span>
          {trip !== item.tripId && <Button disabled={writesBlocked} onClick={() => chooseTrip(item.tripId)}>
            Mở đề nghị
          </Button>}
        </li>)}
      </ul>}
      <div className="sales-filter">
        <label className="field">
          <span>Chuyến</span>
          <select value={trip} disabled={writesBlocked}
            onChange={event => chooseTrip(event.currentTarget.value)}>
            <option value="">Chọn chuyến</option>
            {session.trips.map(item => <option key={item.tripId} value={item.tripId}>{item.label}{integrated && !!item.pendingOfferAmount ? ' · Chờ nhận ' + money(item.pendingOfferAmount) : ''}</option>)}
          </select>
        </label>
        <div className="button-row">
          {integrated
            ? <Button disabled={blocked || queueState === 'loading'} onClick={refreshQueue}>Tải lại danh sách chuyến</Button>
            : <Button disabled={blocked || !trip} onClick={() => { void work(() => showTrip(session, trip)) }}>Tải lại chuyến</Button>}
          {!integrated && <Button disabled={busy} onClick={() => {
            setSession(null)
            setTrip('')
            setReport(null)
            setPending(null)
            setSource('')
            setNotice('')
          }}>Đổi phiên DEV</Button>}
        </div>
      </div>
    </section>}
    {report && <section className="panel panel-content" aria-label="Đối soát chuyến">
      <h2>{report.label}</h2>
      <p>{tripStatus[report.tripStatus] ?? report.tripStatus}</p>
      {report.asOfUtc && <p>Số liệu đến <time dateTime={report.asOfUtc}>{instant.format(new Date(report.asOfUtc))}</time></p>}
      <dl className="sales-filter">
        <div><dt>Kho chính</dt><dd>{amount.format(report.mainQty)} EA / {money(report.mainCost)}</dd></div>
        <div><dt>Trên xe</dt><dd>{amount.format(report.tripQty)} EA / {money(report.tripCost)}</dd></div>
        <div><dt>Quyền A còn giữ</dt><dd>{amount.format(report.aHold)} EA</dd></div>
        <div><dt>Quota B còn lại</dt><dd>{amount.format(report.bQuota)} EA</dd></div>
        <div><dt>Công nợ A</dt><dd>{money(report.arA)}</dd></div>
        <div><dt>Công nợ B</dt><dd>{money(report.arB)}</dd></div>
        <div><dt>Tiền thực giữ</dt><dd>{money(report.custody)}</dd></div>
        <div><dt>Quỹ đã nhận</dt><dd>{money(report.fund)}</dd></div>
        <div><dt>Đã bán và giao</dt><dd>{amount.format(report.soldQty)} EA</dd></div>
        <div><dt>Giá vốn</dt><dd>{money(report.cogs)}</dd></div>
        <div><dt>Đã phân bổ</dt><dd>{money(report.totalAllocated)}</dd></div>
        <div><dt>CustomerCredit</dt><dd>{money(report.customerCredit)}</dd></div>
        {!integrated && <div><dt>Tạm ứng</dt><dd>{amount.format(report.advance)}</dd></div>}
      </dl>
      {report.pendingOfferId && <p>Đề nghị đang chờ nhận {money(report.pendingOfferAmount ?? 0)}.</p>}
    </section>}
    {report && canPost && report.canOffer && !report.pendingOfferId &&
      <form className="panel panel-content" onSubmit={event => submit(event, 'offer')}>
        <h2>Đề nghị nộp tiền</h2>
        <fieldset className="sales-filter" disabled={writesBlocked}>
          <Field name="offeredAmount" label="Số tiền đề nghị nộp" type="number" min="0.0001" step="0.0001" required />
          <Button type="submit" variant="primary">Gửi đề nghị nộp tiền</Button>
        </fieldset>
      </form>}
    {report?.cashDiscrepancy && <section className="panel panel-content" aria-label="Hồ sơ chênh lệch nộp tiền">
      <h2>Hồ sơ chênh lệch đang mở</h2>
      <p>Đề nghị {money(report.cashDiscrepancy.offeredAmount)} · Thực đếm {money(report.cashDiscrepancy.countedAmount)}</p>
      <p>{report.cashDiscrepancy.difference < 0 ? 'Thiếu' : 'Thừa'} {money(Math.abs(report.cashDiscrepancy.difference))}</p>
      <p className="c3-source">Mã CASE {report.cashDiscrepancy.caseId} · Đề nghị {report.cashDiscrepancy.offerId}</p>
      <p>Người kiểm đếm: {report.cashDiscrepancy.countedBy} · Người phụ trách: {report.cashDiscrepancy.assignee}</p>
      <p>Hạn xử lý: {instant.format(new Date(report.cashDiscrepancy.dueAt))} · Bằng chứng: {report.cashDiscrepancy.evidenceRef}</p>
      <p role="status">Chưa nhập quỹ; phải xử lý hồ sơ theo quy trình đối soát.</p>
      {report.cashDiscrepancy.latestRecount && <p>Kiểm đếm lại gần nhất: {money(report.cashDiscrepancy.latestRecount.countedAmount)} · {report.cashDiscrepancy.latestRecount.countedBy} · {report.cashDiscrepancy.latestRecount.evidenceRef}</p>}
      {integrated && canPost && report.cashDiscrepancy.recountApprovalId &&
        <form key={report.cashDiscrepancy.recountApprovalId} onSubmit={event => submit(event, 'recount')}>
          <h3>Kiểm đếm lại theo phê duyệt</h3>
          <p>Mã duyệt {report.cashDiscrepancy.recountApprovalId}. Chỉ ghi nhập quỹ khi thực đếm khớp chính xác đề nghị.</p>
          <fieldset className="sales-filter" disabled={writesBlocked}>
            <Field name="countedAmount" label="Số tiền kiểm đếm lại (VND)" type="number" min="0" step="1" required />
            <Field name="evidenceRef" label="Bằng chứng kiểm đếm lại" maxLength={256} required />
            <label><input type="checkbox" name="counted" required /> Tôi đã kiểm đếm lại thực tế</label>
            <Button type="submit" variant="primary">Xác nhận kiểm đếm lại</Button>
          </fieldset>
        </form>}
    </section>}
    {w3cBlocked && <p role="alert">Không thể xác minh kho lưu yêu cầu gốc hoặc khóa trình duyệt. Đã chặn ghi nghiệp vụ.</p>}
    {report && canPost && report.canAccept && report.pendingOfferId &&
      <form key={report.tripId + ':' + report.pendingOfferId}
        className="panel panel-content" onSubmit={event => submit(event, 'accept')}>
        <h2>Thủ quỹ nhận tiền</h2>
        <p className="c3-source">Mã đề nghị {report.pendingOfferId}</p>
        <fieldset className="sales-filter" disabled={writesBlocked}>
          {integrated
            ? <Field name="countedAmount" label="Số tiền kiểm đếm (VND)" type="number"
                min={report.cashDiscrepancyEnabled ? "0" : "0.0001"} step={report.cashDiscrepancyEnabled ? "1" : "0.0001"} required />
            : <Field name="countEvidenceRef" label="Chứng cứ kiểm đếm" maxLength={128} required />}
          {report.cashDiscrepancyEnabled && <>
            <label><input type="checkbox" name="counted" required /> Tôi đã kiểm đếm thực tế</label>
            <p>Tiền đề nghị: {money(report.pendingOfferAmount ?? 0)}. Nếu không khớp, bắt buộc lập CASE thay vì nhập quỹ.</p>
            <Field name="evidenceRef" label="Bằng chứng kiểm đếm (khi chênh lệch)" maxLength={256} />
            <label className="field"><span>Người phụ trách (khi chênh lệch)</span>
              <select name="assignee" defaultValue=""><option value="">Chọn người phụ trách</option>
                {report.cashDiscrepancyAssignees?.map(actor => <option key={actor} value={actor}>{actor}</option>)}
              </select>
            </label>
            <Field name="dueAt" label="Hạn xử lý (giờ thiết bị, khi chênh lệch)" type="datetime-local" />
          </>}
          <Button type="submit" variant="primary">{report.cashDiscrepancyEnabled ? 'Xác nhận kiểm đếm' : 'Xác nhận đã nhận tiền'}</Button>
        </fieldset>
      </form>}
    {report && canPost && report.canUnload && (carryStock || report.soldQty > 0 || report.canZeroHandoff) &&
      <form className="panel panel-content" onSubmit={event => submit(event, 'unload')}>
        <h2>{carryStock ? 'Trả hàng về kho' : 'Bàn giao chuyến'}</h2>
        {(report.custody !== 0 || report.pendingOfferId) && <p>Hoàn tất nộp và nhận tiền trước khi trả xe.</p>}
        <Button type="submit" variant="primary" disabled={writesBlocked || report.custody !== 0 || !!report.pendingOfferId}>
          {carryStock ? 'Trả hàng tồn xe' : 'Bàn giao để đối soát'}
        </Button>
      </form>}
    {recovery && <section className="panel panel-content" aria-label="Khôi phục yêu cầu">
      <h2>Khôi phục yêu cầu</h2>
      <p className="c3-source">Mã yêu cầu {recovery.commandId}</p>
      <div className="button-row">
        <Button disabled={blocked} onClick={() => resolve(recovery, true, false, !!w3cState.original)}>Tra cứu yêu cầu</Button>
        <Button disabled={blocked} onClick={() => resolve(recovery, false, false, !!w3cState.original)}>Gửi lại cùng yêu cầu</Button>
      </div>
    </section>}
    {!online && <p role="status">Cần kết nối để ghi nghiệp vụ.</p>}
    {integrated && online && queueState === 'loading' && <p role="status">Đang xác minh dữ liệu chuyến…</p>}
    {queueNotice && <p role={queueState === 'invalid' ? 'alert' : 'status'}>{queueNotice}</p>}
    {notice && <p role="status">{notice}</p>}
    {source && <p className="c3-source">Mã nguồn {source}</p>}
  </Container>
}
