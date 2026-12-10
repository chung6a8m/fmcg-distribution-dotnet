import { writeFile } from 'node:fs/promises'
import { join } from 'node:path'
import { expect, test } from '@playwright/test'
import { open, auth } from '../e2e-app03-7/return-refund'
import { app, accounting, get, type Preview, type Closure, type ClosureHistory } from '../e2e-app05-2/fixture'

test('reconcile and close the original W3D trip', async ({ context, request }) => {
  const runId = process.env.APP02C1_RUN_ID!
  const trip = process.env.B01W3D_TRIP!
  const delivery = process.env.B01W3D_DELIVERY!
  const sourceLine = process.env.B01W3D_SOURCE_LINE!
  const cutoff = new Date(process.env.B01W3D_CUTOFF!).toISOString()
  const folder = process.env.B01W3D_CLOSE_DIR!
  for (const id of [trip, delivery, sourceLine])
    expect(id).toMatch(/^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i)
  expect(cutoff).toBe('2026-11-23T03:00:00.000Z')
  const path = app + '/' + trip
  const before = await get<Preview>(request, path)
  expect(before.canClose).toBe(false)
  expect(before.work).toContainEqual(expect.objectContaining({ sourceKind: 'D4_RECONCILIATION', sourceId: sourceLine, relatedId: delivery }))
  const page = await open(context, 'RECONCILER', 'finance')
  await page.getByLabel('Từ (gồm)').fill('2026-11-23T00:00:00+07:00')
  await page.getByLabel('Cutoff (loại trừ)').fill('2026-11-23T10:00:00+07:00')
  await page.getByLabel('Đối soát tính đến').fill('2026-11-23T10:00:00+07:00')
  const [reportResponse] = await Promise.all([
    page.waitForResponse(r => r.url().endsWith(accounting + '/reconcile') && r.request().method() === 'POST', { timeout: 20_000 }),
    page.getByRole('button', { name: 'Chạy đối soát', exact: true }).click(),
  ])
  const report = await reportResponse.json()
  expect(reportResponse.status()).toBe(200)
  expect(report.report.status).toBe('RECONCILED_OK')
  expect(report.lines).toEqual([expect.objectContaining({ sourceLineId: sourceLine, deliveryId: delivery, status: 'RECONCILED_OK' })])
  const reconcile = { request: reportResponse.request().postDataJSON(), response: report, httpStatus: reportResponse.status() }
  const partial = { runId, tenant: 'tenant-a', trip, delivery, sourceLine, before, reconcile }
  await writeFile(join(folder, 'browser.json'), JSON.stringify({ ...partial, status: 'INCOMPLETE' }, null, 2))
  await expect(page.getByRole('region', { name: 'Kết quả đối soát' })).toContainText(report.report.id)
  const ready = await get<Preview>(request, path)
  expect(ready).toMatchObject({ state: 'READY', canClose: true, work: [] })
  const ops = await open(context, 'OPS', 'trip-close?trip=' + trip)
  await ops.getByRole('button', { name: 'Đóng chuyến', exact: true }).press('Enter')
  const dialog = ops.getByRole('dialog', { name: 'Xác nhận đóng chuyến' })
  const [closeResponse] = await Promise.all([
    ops.waitForResponse(r => r.url().endsWith(path + '/close') && r.request().method() === 'POST', { timeout: 20_000 }),
    dialog.getByRole('button', { name: 'Xác nhận đóng chuyến', exact: true }).click(),
  ])
  const closure: Closure = await closeResponse.json()
  expect(closeResponse.status()).toBe(200)
  expect(closure).toMatchObject({ tripId: trip, status: 'CLOSED', openWorkCount: 0 })
  const close = { request: closeResponse.request().postDataJSON(), response: closure, httpStatus: closeResponse.status() }
  const replay = await request.post(path + '/close', { headers: auth('OPS'), data: close.request })
  expect(replay.status()).toBe(200)
  expect(await replay.json()).toEqual(closure)
  const read = await get<ClosureHistory>(request, path + '/closure')
  expect(read).toEqual({ closure, currentOpenWorkCount: 0 })
  await writeFile(join(folder, 'browser.json'), JSON.stringify({ ...partial, ready, close, read, status: 'PASS' }, null, 2))
})
