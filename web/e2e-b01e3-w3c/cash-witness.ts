import type { Page } from '@playwright/test'

// The enclosing label also contains option text. Use the actual accessible
// combobox name, scoped to the assigned-trip region, not label text matching.
export const tripSelector = (page: Page) => page.getByRole('region', {
  name: 'Chuyến được phân công', exact: true,
}).getByRole('combobox', { name: 'Chuyến', exact: true })

const guid = /^[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12}$/i
const safeId = (value: unknown) => typeof value === 'string' && guid.test(value) ? value : null
const safeActor = (value: unknown) => typeof value === 'string' && /^[a-zA-Z0-9_-]{1,64}$/.test(value) ? value : null
const numeric = (value: unknown) => typeof value === 'number' && Number.isFinite(value) ? value : null
const flag = (value: unknown) => typeof value === 'boolean' ? value : null
function object(value: unknown): Record<string, unknown> {
  if (typeof value !== 'object' || value === null || Array.isArray(value)) throw new Error('body shape')
  return value as Record<string, unknown>
}

export type Endpoint = 'session' | 'queue' | 'report' | 'work'

// Allowlisted projection of already-received JSON only. Never serialize
// complete responses, request headers, credentials, storage or free text.
export function projectRead(endpoint: Endpoint, body: unknown, trip: string) {
  if (endpoint === 'session') {
    const x = object(body)
    return { tenantId: safeActor(x.tenantId), actorId: safeActor(x.actorId),
      sessionId: typeof x.sessionId === 'string' && /^[a-f0-9]{32}$/.test(x.sessionId) ? x.sessionId : null,
      cashier: Array.isArray(x.handoffRoles) && x.handoffRoles.includes('cashier'),
      caseWork: flag(x.cashDiscrepancyWork) }
  }
  const offerFields = (x: Record<string, unknown>) => ({
    tripId: safeId(x.tripId), pendingOfferId: safeId(x.pendingOfferId),
    pendingOfferAmount: numeric(x.pendingOfferAmount),
  })
  if (endpoint === 'report') {
    const x = object(body)
    return { ...offerFields(x), canAccept: flag(x.canAccept),
      cashDiscrepancyEnabled: flag(x.cashDiscrepancyEnabled),
      assigneePresent: Array.isArray(x.cashDiscrepancyAssignees) && x.cashDiscrepancyAssignees.includes('app05-assignee'),
      caseId: x.cashDiscrepancy == null ? null : safeId(object(x.cashDiscrepancy).caseId) }
  }
  if (!Array.isArray(body)) throw new Error('body shape')
  const rows = body.map(object)
  if (endpoint === 'queue') return {
    rowCount: rows.length, matches: rows.filter(x => x.tripId === trip).map(offerFields),
  }
  return { rowCount: rows.length, matches: rows.map(x => ({ x, original: object(x.original) }))
    .filter(({ original }) => original.tripId === trip).map(({ x, original }) => ({
      tripId: safeId(original.tripId), offerId: safeId(original.offerId), caseId: safeId(original.caseId),
      canReport: flag(x.canReport), canPropose: flag(x.canPropose), canApprove: flag(x.canApprove),
    })) }
}

// Read observable committed UI state; no mutation, polling, storage or HTML
// dump. Record both the historical locator and the native control inventory.
export async function captureTripUi(page: Page, trip: string, offer: string) {
  const region = page.getByRole('region', { name: 'Chuyến được phân công', exact: true })
  const countButton = page.getByRole('button', { name: 'Xác nhận kiểm đếm', exact: true })
  const recountButton = page.getByRole('button', { name: 'Xác nhận kiểm đếm lại', exact: true })
  const enabled = (button: ReturnType<Page['getByRole']>) =>
    button.evaluateAll(nodes => nodes.length === 1 && !nodes[0].matches(':disabled') && nodes[0].getAttribute('aria-disabled') !== 'true')
  const selects = await region.locator('select').evaluateAll((nodes, expected) => nodes.map(node => {
    const select = node as HTMLSelectElement
    const options = Array.from(select.options)
    const uuid = /^[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12}$/i
    return { optionCount: options.length,
      optionValues: options.map(x => x.value === '' || uuid.test(x.value) ? x.value : null),
      targetCount: options.filter(x => x.value === expected).length,
      selectedValue: select.value === '' || uuid.test(select.value) ? select.value : null,
      disabled: select.matches(':disabled') }
  }), trip)
  return { regionCount: await region.count(), roleMatches: await tripSelector(page).count(),
    legacyMatches: await page.getByLabel('Chuyến', { exact: true }).count(), selects,
    reportVisible: await page.getByRole('region', { name: 'Đối soát chuyến', exact: true }).isVisible(),
    offerVisible: await page.getByText('Mã đề nghị ' + offer, { exact: true }).isVisible(),
    countEnabled: await enabled(countButton), recountEnabled: await enabled(recountButton),
    loading: await page.getByText('Đang xác minh dữ liệu chuyến…', { exact: true }).isVisible(),
    recoveryVisible: await page.getByRole('region', { name: 'Khôi phục yêu cầu', exact: true }).isVisible(),
    caseVisible: await page.getByRole('region', { name: 'Hồ sơ chênh lệch nộp tiền', exact: true }).isVisible(),
    alerts: await page.getByRole('alert').count() }
}
