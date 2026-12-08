// Local original-command journal, scoped to signed synthetic DEV session.
// No credentials or offline command delivery. Preserve the exact JSON string.
export type CashSale = {
  producerId: string; commandId: string; sourceNumber: string; tripId: string
  customerId: string; shipToSnapshotId: string; selectionId: string; outletId: string | null
  tripManifestLineId: string; skuId: string; baseQuantity: number; countedCashAmount: number
  currency: 'VND'; counted: true
}
export type PendingCashSale = { body: string; command: CashSale }
export type SaleJournal = { pending: PendingCashSale | null; invalid: boolean }
export const guid = /^[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12}$/i
export const whole = (n: unknown): n is number =>
  typeof n === 'number' && Number.isSafeInteger(n) && n > 0 && n <= 999999999999999
const keys = 'baseQuantity,commandId,counted,countedCashAmount,currency,customerId,outletId,producerId,selectionId,shipToSnapshotId,skuId,sourceNumber,tripId,tripManifestLineId'
export function decodeCashSale(body: string, actor: string): PendingCashSale | null {
  try {
    const c = JSON.parse(body) as CashSale
    if (Object.keys(c).sort().join(',') !== keys || c.producerId !== actor ||
        typeof c.commandId !== 'string' || !guid.test(c.commandId) ||
        c.sourceNumber !== 'W3B-' + c.commandId || c.counted !== true || c.currency !== 'VND' ||
        !whole(c.baseQuantity) || !whole(c.countedCashAmount) ||
        ![c.tripId, c.customerId, c.shipToSnapshotId, c.selectionId, c.tripManifestLineId, c.skuId]
          .every(x => typeof x === 'string' && guid.test(x)) ||
        (c.outletId !== null && (typeof c.outletId !== 'string' || !guid.test(c.outletId)))) return null
    return { body, command: c }
  } catch { return null }
}
export function readSaleJournal(storage: Pick<Storage, 'getItem'>, key: string, actor: string): SaleJournal {
  try {
    const raw = storage.getItem(key)
    if (raw === null) return { pending: null, invalid: false }
    const pending = decodeCashSale(raw, actor)
    return { pending, invalid: pending === null }
  } catch { return { pending: null, invalid: true } }
}
export type CashOutcome = { status: string; outcomeCode: string | null; reasonCode: string | null; sourceId: string | null; replayed?: boolean }
export function terminalCashOutcome(result: CashOutcome): boolean {
  return (result.status === 'APPLIED' && result.outcomeCode === 'B01E3_W3A_POSTED' &&
    typeof result.sourceId === 'string' && guid.test(result.sourceId)) ||
    (result.status === 'REJECTED' && result.outcomeCode === 'B01E3_W3A_REJECTED' &&
      result.sourceId === null && typeof result.reasonCode === 'string' && !!result.reasonCode)
}
