import { writeFile } from 'node:fs/promises'
import { join } from 'node:path'
import { expect, test, type BrowserContext } from '@playwright/test'
import { auth } from '../e2e-app03-7/return-refund'
import { app, accounting, get, type Preview, type Closure, type ClosureHistory } from '../e2e-app05-2/fixture'

test('reconcile and close the original W3D trip', async ({ browser, request }) => {
  const runId = process.env.APP02C1_RUN_ID!
  const trip = process.env.B01W3D_TRIP!
  const delivery = process.env.B01W3D_DELIVERY!
  const sourceLine = process.env.B01W3D_SOURCE_LINE!
  const cutoff = new Date(process.env.B01W3D_CUTOFF!).toISOString()
  const folder = process.env.B01W3D_CLOSE_DIR!
  const tenant = 'tenant-a'
  const contexts: BrowserContext[] = []
  const identities: unknown[] = []
  const evidence: Record<string, unknown> = { runId, tenant, trip, delivery, sourceLine, identities }
  async function save(stage: string, status = 'INCOMPLETE') {
    await writeFile(join(folder, 'browser.json'), JSON.stringify({ ...evidence, stage, status }, null, 2))
  }
  async function openRole(role: 'RECONCILER' | 'OPS', route: string) {
    // Separate browser storage, same owned DEV host and persistent database.
    const actor = role === 'RECONCILER' ? 'app03-d4-reconciler' : 'app05-tenant-ops'
    const isolated = await browser.newContext({ baseURL: process.env.APP02C1_WEB_URL!, serviceWorkers: 'block' })
    contexts.push(isolated)
    const page = await isolated.newPage()
    await save(role + '-sign-in')
    await page.goto('/')
    const sessionPromise = page.waitForResponse(r => new URL(r.url()).pathname === '/api/synthetic/app03/session' && r.request().method() === 'GET')
    await page.getByLabel('Mã truy cập DEV').fill(process.env['APP03_' + role + '_TOKEN']!)
    await page.getByRole('button', { name: 'Kết nối', exact: true }).click()
    const response = await sessionPromise
    const identity = await response.json()
    const scope = { role, sessionHttpStatus: response.status(), tenantId: identity.tenantId,
      actorId: identity.actorId, sessionId: identity.sessionId, businessDate: identity.businessDate,
      permission: role === 'RECONCILER' ? identity.accountingRoles?.includes('reconciler') === true : identity.tripClose === true }
    evidence.lastSession = scope
    await save(role + '-session-observed')
    expect(response.status()).toBe(200)
    expect(scope).toMatchObject({ tenantId: tenant, actorId: actor, sessionId: runId, businessDate: '2026-11-23', permission: true })
    await expect(page.getByText(tenant + ' · ' + actor, { exact: true })).toBeVisible()
    await expect(page.getByRole('navigation', { name: 'Công việc DEV' })).toBeVisible()
    const requested = new URL('/work/' + route, process.env.APP02C1_WEB_URL!)
    await page.goto(requested.pathname + requested.search)
    await expect(page.getByText(tenant + ' · ' + actor, { exact: true })).toBeVisible()
    await expect(page).toHaveURL(url => url.pathname === requested.pathname &&
      [...requested.searchParams].every(([key, value]) => url.searchParams.get(key) === value))
    const actual = new URL(page.url())
    identities.push({ ...scope, route: actual.pathname, selectedTrip: actual.searchParams.get('trip') })
    await save(role + '-route-confirmed')
    return page
  }
  try {
    for (const id of [trip, delivery, sourceLine])
      expect(id).toMatch(/^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i)
    expect(cutoff).toBe('2026-11-23T03:00:00.000Z')
    const path = app + '/' + trip
    const before = await get<Preview>(request, path)
    evidence.before = before
    await save('before-reconciliation')
    expect(before.canClose).toBe(false)
    expect(before.work).toContainEqual(expect.objectContaining({ sourceKind: 'D4_RECONCILIATION', sourceId: sourceLine, relatedId: delivery }))
    const page = await openRole('RECONCILER', 'finance')
    await page.getByLabel('Từ (gồm)').fill('2026-11-23T00:00:00+07:00')
    await page.getByLabel('Cutoff (loại trừ)').fill('2026-11-23T10:00:00+07:00')
    await page.getByLabel('Đối soát tính đến').fill('2026-11-23T10:00:00+07:00')
    const [reportResponse] = await Promise.all([
      page.waitForResponse(r => r.url().endsWith(accounting + '/reconcile') && r.request().method() === 'POST', { timeout: 20_000 }),
      page.getByRole('button', { name: 'Chạy đối soát', exact: true }).click(),
    ])
    const report = await reportResponse.json()
    evidence.reconcile = { request: reportResponse.request().postDataJSON(), response: report, httpStatus: reportResponse.status() }
    await save('reconciliation-observed')
    expect(reportResponse.status()).toBe(200)
    expect(report.report.status).toBe('RECONCILED_OK')
    expect(report.lines).toEqual([expect.objectContaining({ sourceLineId: sourceLine, deliveryId: delivery, status: 'RECONCILED_OK' })])
    await expect(page.getByRole('region', { name: 'Kết quả đối soát' })).toContainText(report.report.id)
    const ready = await get<Preview>(request, path)
    evidence.ready = ready
    await save('readiness-observed')
    expect(ready).toMatchObject({ state: 'READY', canClose: true, work: [] })
    const ops = await openRole('OPS', 'trip-close?trip=' + trip)
    const closeButton = ops.getByRole('button', { name: 'Đóng chuyến', exact: true })
    await expect(closeButton).toBeVisible()
    await expect(closeButton).toBeEnabled()
    await save('close-button-ready')
    await closeButton.press('Enter')
    const dialog = ops.getByRole('dialog', { name: 'Xác nhận đóng chuyến' })
    await expect(dialog).toBeVisible()
    await save('close-dialog-visible')
    const [closeResponse] = await Promise.all([
      ops.waitForResponse(r => r.url().endsWith(path + '/close') && r.request().method() === 'POST', { timeout: 20_000 }),
      dialog.getByRole('button', { name: 'Xác nhận đóng chuyến', exact: true }).click(),
    ])
    const original = closeResponse.request().postDataJSON()
    evidence.close = { request: original, httpStatus: closeResponse.status() }
    await save('close-response-observed')
    const closure: Closure = await closeResponse.json()
    evidence.close = { request: original, response: closure, httpStatus: closeResponse.status() }
    await save('close-outcome-observed')
    expect(closeResponse.status()).toBe(200)
    expect(original.expectedRevision).toBe(ready.revision)
    expect(closure).toMatchObject({ tripId: trip, status: 'CLOSED', openWorkCount: 0, closedBy: 'app05-tenant-ops' })
    const replay = await request.post(path + '/close', { headers: auth('OPS'), data: original })
    expect(replay.status()).toBe(200)
    expect(await replay.json()).toEqual(closure)
    const read = await get<ClosureHistory>(request, path + '/closure')
    expect(read).toEqual({ closure, currentOpenWorkCount: 0 })
    evidence.read = read
    await save('closure-recovered', 'PASS')
  } finally {
    await Promise.all(contexts.map(context => context.close()))
  }
})
