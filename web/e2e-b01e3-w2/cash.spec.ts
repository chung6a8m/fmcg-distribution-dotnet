import { expect, test } from '@playwright/test'
import { renameSync, writeFileSync, readFileSync } from 'node:fs'
import { join } from 'node:path'

const api = '/api/synthetic/app03/b-cash'
type Receipt = { runId: string; tenant: string; phase: string; trip: string; customer: string;
  selection: string; snapshot: string; addressCommand: string; proposalCommand: string;
  requestJson: string; posts: number; lookups: number; status: 'INCOMPLETE_OR_FAILED' | 'PASS' }

test('cash proposal remains PENDING after lost ACK and new ordinary Owner host', async ({ page }) => {
  const { APP02C1_RUN_ID: runId, B01W2_DIR: directory, B01W2_PHASE: phase,
    B01W2_TENANT: tenant, B01W2_TRIP: trip, B01W2_CUSTOMER: customer,
    B01W2_SELECTION: selection, B01W2_SNAPSHOT: snapshot,
    B01W2_ADDRESS_COMMAND: addressCommand, B01W2_TOKEN: token } = process.env
  if (!runId || !directory || !phase || !tenant || !trip || !customer || !selection ||
      !snapshot || !addressCommand || !token) throw new Error('W2 signed phase context missing')
  const file = join(directory, phase + '-' + tenant + '.json')
  const receipt: Receipt = { runId, tenant, phase, trip, customer, selection, snapshot,
    addressCommand, proposalCommand: '', requestJson: '', posts: 0, lookups: 0,
    status: 'INCOMPLETE_OR_FAILED' }
  function checkpoint() {
    writeFileSync(file + '.tmp', JSON.stringify(receipt, null, 2))
    renameSync(file + '.tmp', file)
  }
  let requestError: unknown
  page.on('request', request => {
    if (request.method() === 'POST' && new URL(request.url()).pathname === api + '/proposals') {
      try { receipt.posts++; checkpoint() } catch (e) { requestError ??= e }
    }
  })
  try {
    checkpoint()
    await page.goto('/')
    await page.getByLabel('Mã truy cập DEV').evaluate((input: HTMLInputElement, value) => {
      input.value = value
    }, token)
    await page.getByRole('button', { name: 'Kết nối', exact: true }).click()
    await expect(page.getByRole('navigation', { name: 'Công việc DEV' })).toBeVisible()
    await page.goto('/work/b-cash')
    await expect(page.getByRole('heading', { name: 'Đề xuất tiền mặt B — kiểm chứng DEV' })).toBeVisible()
    await expect(page.getByText('Quyền và phạm vi checker độc lập đang chờ quyết định Owner.', { exact: false })).toBeVisible()
    await page.getByLabel('Chuyến B được phân công').selectOption(trip)
    if (phase === 'propose') {
      await page.getByLabel('Địa chỉ D2 đã gắn bất biến').selectOption(snapshot)
      const confirm = page.getByLabel('Tôi đã tự đếm số tiền mặt nêu trên; đây chưa phải xác minh độc lập.')
      await expect(confirm).not.toBeChecked()
      await page.getByLabel('Tiền mặt VND đã thực sự đếm để đề xuất').fill('20000')
      await expect(page.getByRole('button', { name: 'Lưu đề xuất PENDING' })).toBeDisabled()
      await confirm.check()
      await page.route('**' + api + '/proposals', async route => {
        const body = route.request().postDataJSON()
        expect(body).toMatchObject({
          tripId: trip, customerId: customer, selectionId: selection,
          shipToSnapshotId: snapshot, outletId: null, currency: 'VND', amount: 20000, counted: true,
        })
        receipt.proposalCommand = body.commandId
        receipt.requestJson = JSON.stringify(body)
        const response = await route.fetch()
        const result = await response.json()
        expect(response.status()).toBe(200)
        expect(result).toMatchObject({ httpStatus: 200, code: 'APPLIED', id: body.commandId, replayed: false })
        checkpoint()
        await route.abort()
      }, { times: 1 })
      await page.getByRole('button', { name: 'Lưu đề xuất PENDING' }).click()
      const pending = page.getByRole('region', { name: 'Khôi phục đề xuất tiền mặt gốc' })
      await expect(pending).toContainText(receipt.proposalCommand)
      await expect(page.getByRole('status').filter({ hasText: 'Giữ nguyên lệnh' })).toBeVisible()
      const originalUrl = api + '/trips/' + trip + '/commands/' + receipt.proposalCommand
      const [response] = await Promise.all([
        page.waitForResponse(r => new URL(r.url()).pathname === originalUrl && r.request().method() === 'GET'),
        pending.getByRole('button', { name: 'Tra cứu đề xuất gốc' }).click(),
      ])
      expect(response.status()).toBe(200)
      const value = await response.json()
      expect(value).toMatchObject({ httpStatus: 200, code: 'APPLIED', id: receipt.proposalCommand, replayed: true })
      receipt.lookups++
      await expect(pending).toHaveCount(0)
    } else {
      const original = JSON.parse(readFileSync(join(directory, 'propose-' + tenant + '.json'), 'utf8')) as Receipt
      expect(original).toMatchObject({ runId, tenant, trip, customer, selection, snapshot,
        addressCommand, status: 'PASS', posts: 1, lookups: 1 })
      receipt.proposalCommand = original.proposalCommand
      receipt.requestJson = original.requestJson
      checkpoint()
      await expect(page.getByText('Mã gốc ' + original.proposalCommand, { exact: false })).toBeVisible()
      const outcome = await page.evaluate(async ({ path, bearer }) => {
        const response = await fetch(path, {
          headers: { Authorization: 'Bearer ' + bearer }, cache: 'no-store',
          signal: AbortSignal.timeout(15_000),
        })
        return { status: response.status, body: await response.json() }
      }, { path: api + '/trips/' + trip + '/commands/' + original.proposalCommand, bearer: token })
      expect(outcome.status).toBe(200)
      expect(outcome.body).toMatchObject({
        httpStatus: 200, code: 'APPLIED', id: original.proposalCommand, replayed: true,
      })
      receipt.lookups++
    }
    if (requestError) throw requestError
    expect(receipt.posts).toBe(phase === 'propose' ? 1 : 0)
    expect(receipt.lookups).toBe(1)
    receipt.status = 'PASS'
    checkpoint()
  } finally { checkpoint() }
})
