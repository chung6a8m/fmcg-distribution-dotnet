import { expect, test } from '@playwright/test'
import { renameSync, writeFileSync, readFileSync } from 'node:fs'
import { join } from 'node:path'

const api = '/api/synthetic/app03/b-address'
type Receipt = { runId: string; tenant: string; phase: string; trip: string; customer: string;
  selection: string; commandId: string; snapshotId: string; requestJson: string;
  posts: number; lookups: number; status: 'INCOMPLETE_OR_FAILED' | 'PASS' }
test('ordinary writer binds immutable C1 selection and recovers after new host', async ({ page }) => {
  const { APP02C1_RUN_ID: runId, B01W1_DIR: directory, B01W1_PHASE: phase,
    B01W1_TENANT: tenant, B01W1_TRIP: trip, B01W1_CUSTOMER: customer,
    B01W1_SELECTION: selection, B01W1_TOKEN: token } = process.env
  if (!runId || !directory || !phase || !tenant || !trip || !customer || !selection || !token)
    throw new Error('Owned W1 context missing')
  const file = join(directory, phase + '-' + tenant + '.json')
  const receipt: Receipt = { runId, tenant, phase, trip, customer, selection,
    commandId: '', snapshotId: '', requestJson: '', posts: 0, lookups: 0, status: 'INCOMPLETE_OR_FAILED' }
  function checkpoint() {
    writeFileSync(file + '.tmp', JSON.stringify(receipt, null, 2))
    renameSync(file + '.tmp', file)
  }
  let error: unknown
  page.on('request', req => {
    if (req.method() === 'POST' && new URL(req.url()).pathname === api + '/bind') {
      try { receipt.posts++; checkpoint() } catch (e) { error ??= e }
    }
  })
  try {
    checkpoint()
    await page.goto('/')
    await page.getByLabel('Mã truy cập DEV').evaluate((input: HTMLInputElement, value) => { input.value = value }, token)
    await page.getByRole('button', { name: 'Kết nối', exact: true }).click()
    await expect(page.getByRole('navigation', { name: 'Công việc DEV' })).toBeVisible()
    await page.goto('/work/b-address')
    await expect(page.getByRole('heading', { name: 'Gắn địa chỉ giao B — kiểm chứng DEV' })).toBeVisible()
    await page.getByLabel('Chuyến giao B đang được phân công').selectOption(trip)
    if (phase === 'bind') {
      const selectionInput = page.getByLabel('Khách hàng và địa chỉ đã chọn tại C1')
      await expect(selectionInput).toBeEnabled()
      await selectionInput.selectOption(selection)
      await expect(page.getByRole('button', { name: 'Gắn địa chỉ D2 cho chuyến' })).toBeDisabled()
      await page.getByLabel('Tôi đã kiểm tra khách hàng, chuyến và địa chỉ gốc.').check()
      let originalStatus = 0
      await page.route('**' + api + '/bind', async route => {
        const body = route.request().postDataJSON()
        expect(body).toMatchObject({ tripId: trip, customerId: customer, selectionId: selection, outletId: null })
        receipt.commandId = body.commandId
        receipt.requestJson = JSON.stringify(body)
        const response = await route.fetch()
        originalStatus = response.status()
        const result = await response.json()
        expect(originalStatus).toBe(200)
        expect(result).toMatchObject({ code: 'APPLIED', replayed: false })
        receipt.snapshotId = result.id
        checkpoint()
        await route.abort()
      }, { times: 1 })
      await page.getByRole('button', { name: 'Gắn địa chỉ D2 cho chuyến' }).click()
      const pending = page.getByRole('region', { name: 'Khôi phục lệnh gắn địa chỉ' })
      await expect(pending).toContainText(receipt.commandId)
      await expect(page.getByRole('status').filter({ hasText: 'Giữ nguyên yêu cầu gốc' })).toBeVisible()
      const lookup = api + '/trips/' + trip + '/commands/' + receipt.commandId
      const [response] = await Promise.all([
        page.waitForResponse(r => new URL(r.url()).pathname === lookup && r.request().method() === 'GET'),
        pending.getByRole('button', { name: 'Tra cứu lệnh gốc' }).click(),
      ])
      const result = await response.json()
      receipt.lookups++
      expect(response.status()).toBe(200)
      expect(result).toMatchObject({ code: 'APPLIED', httpStatus: 200, id: receipt.snapshotId, replayed: true })
      await expect(pending).toHaveCount(0)
      await expect(page.getByText('Snapshot ' + receipt.snapshotId, { exact: false })).toBeVisible()
    } else {
      const old = JSON.parse(readFileSync(join(directory, 'bind-' + tenant + '.json'), 'utf8')) as Receipt
      expect(old).toMatchObject({ runId, tenant, trip, customer, selection, status: 'PASS', posts: 1, lookups: 1 })
      receipt.commandId = old.commandId
      receipt.snapshotId = old.snapshotId
      receipt.requestJson = old.requestJson
      checkpoint()
      await expect(page.getByText('Snapshot ' + receipt.snapshotId, { exact: false })).toBeVisible()
      // Initial navigation has already loaded the immutable snapshot into the UI.
      // Query the original outcome once, without racing an unrelated refresh.
      const lookup = api + '/trips/' + trip + '/commands/' + old.commandId
      const observed = await page.evaluate(async ({ path, bearer }) => {
        const response = await fetch(path, {
          headers: { Authorization: 'Bearer ' + bearer }, cache: 'no-store',
          signal: AbortSignal.timeout(15_000),
        })
        const body = await response.json() as { id: string; httpStatus: number; code: string; replayed: boolean }
        return { status: response.status, body }
      }, { path: lookup, bearer: token })
      expect(observed.status).toBe(200)
      expect(observed.body).toMatchObject({ id: old.snapshotId, httpStatus: 200, code: 'APPLIED', replayed: true })
      receipt.lookups++
    }
    if (error) throw error
    expect(receipt.posts).toBe(phase === 'bind' ? 1 : 0)
    expect(receipt.lookups).toBe(1)
    receipt.status = 'PASS'
    checkpoint()
  } finally { checkpoint() }
})
