import { expect, test } from '@playwright/test'
import { renameSync, writeFileSync, readFileSync } from 'node:fs'
import { join } from 'node:path'

const api = '/api/synthetic/app03/b-cash'
test('W3B actual cash sale: lost ACK, journal lookup and fresh-browser history', async ({ page }) => {
  const { APP02C1_RUN_ID: runId, B01W3B_DIR: directory, B01W3B_PHASE: phase,
    B01W3B_TENANT: tenant, B01W3B_TRIP: trip, B01W3B_CUSTOMER: customer,
    B01W3B_SELECTION: selection, B01W3B_SNAPSHOT: snapshot, B01W3B_SKU: sku,
    B01W3B_MANIFEST: manifest, B01W3B_TOKEN: token } = process.env
  if (!runId || !directory || !phase || !tenant || !trip || !customer || !selection ||
      !snapshot || !sku || !manifest || !token) throw new Error('W3B signed context required')
  const file = join(directory, phase + '-' + tenant + '.json')
  const receipt = { runId, tenant, phase, trip, customer, selection, snapshot, sku, manifest,
    commandId: '', sourceId: '', requestJson: '', posts: 0, lookups: 0,
    outcome: null as unknown, lookup: null as unknown, status: 'INCOMPLETE_OR_FAILED' }
  function checkpoint() {
    writeFileSync(file + '.tmp', JSON.stringify(receipt, null, 2))
    renameSync(file + '.tmp', file)
  }
  page.on('request', request => {
    const path = new URL(request.url()).pathname
    if (request.method() === 'POST' && path === api + '/sales') receipt.posts++
    if (request.method() === 'GET' && path.startsWith(api + '/sales/')) receipt.lookups++
  })
  async function open() {
    await page.goto('/')
    await page.getByLabel('Mã truy cập DEV').evaluate((input: HTMLInputElement, value) => { input.value = value }, token!)
    await page.getByRole('button', { name: 'Kết nối', exact: true }).click()
    await expect(page.getByRole('navigation', { name: 'Công việc DEV' })).toBeVisible()
    await page.goto('/work/b-cash-sale?trip=' + trip)
    await expect(page.getByRole('heading', { name: 'Bán B tiền mặt', exact: true })).toBeVisible()
    await expect(page.getByLabel('Chuyến B được phân công')).toHaveValue(trip!)
  }
  const sale = page.getByRole('button', { name: 'Ghi bán và thực thu B' })
  try {
    checkpoint()
    await open()
    if (phase === 'sell') {
      await page.getByLabel('Địa chỉ giao B đã gắn').selectOption(snapshot)
      await page.getByLabel('Dòng hàng B theo lô').selectOption(manifest)
      await page.getByLabel('Số lượng bán (EA)').fill('2')
      const cash = page.getByLabel('Tiền mặt thực đếm (VND)')
      const confirm = page.getByLabel('Tôi đã đếm đủ số tiền mặt thực nhận.')
      await cash.fill('39999')
      await expect(sale).toBeDisabled()
      await cash.fill('40000')
      await expect(confirm).not.toBeChecked()
      await expect(sale).toBeDisabled()
      await confirm.check()
      await cash.fill('41000')
      await expect(confirm).not.toBeChecked()
      await expect(sale).toBeDisabled()
      await cash.fill('40000')
      await confirm.check()
      await page.route('**' + api + '/sales', async route => {
        const request = route.request()
        receipt.requestJson = request.postData()!
        const input = JSON.parse(receipt.requestJson)
        expect(input).toMatchObject({ tripId: trip, customerId: customer, selectionId: selection,
          shipToSnapshotId: snapshot, skuId: sku, tripManifestLineId: manifest, baseQuantity: 2,
          countedCashAmount: 40000, currency: 'VND', counted: true, outletId: null })
        receipt.commandId = input.commandId
        const response = await route.fetch()
        expect(response.status()).toBe(200)
        const outcome = await response.json()
        expect(outcome).toMatchObject({ status: 'APPLIED', outcomeCode: 'B01E3_W3A_POSTED', replayed: false })
        receipt.sourceId = outcome.sourceId
        receipt.outcome = outcome
        checkpoint()
        await route.abort()
      }, { times: 1 })
      await sale.click()
      await expect(page.getByText('Chưa xác định kết quả hoặc không đọc được quyền hiện hành.', { exact: false })).toBeVisible()
      await expect(page.getByRole('region', { name: 'Khôi phục bán B gốc' })).toContainText(receipt.commandId)
      await expect(sale).toBeDisabled()
      const raw = await page.evaluate(() => Object.keys(localStorage).filter(k => k.startsWith('app03.w3b.original.v1.'))
        .map(k => localStorage.getItem(k)))
      expect(raw).toEqual([receipt.requestJson])
      await page.reload()
      const region = page.getByRole('region', { name: 'Khôi phục bán B gốc' })
      await expect(region).toContainText(receipt.commandId)
      await expect(sale).toBeDisabled()
      const get = page.waitForResponse(r => r.request().method() === 'GET' &&
        new URL(r.url()).pathname.endsWith('/' + receipt.commandId))
      await region.getByRole('button', { name: 'Tra cứu lệnh bán gốc' }).click()
      const response = await get
      expect(response.status()).toBe(200)
      receipt.lookup = await response.json()
      expect(receipt.lookup).toMatchObject({ sourceId: receipt.sourceId, outcomeCode: 'B01E3_W3A_POSTED', replayed: true })
      await expect(region).toHaveCount(0)
      await expect(page.getByRole('region', { name: 'Kết quả lệnh bán B' })).toContainText(receipt.sourceId)
      expect(receipt.posts).toBe(1)
    } else {
      const original = JSON.parse(readFileSync(join(directory, 'sell-' + tenant + '.json'), 'utf8'))
      expect(original.status).toBe('PASS')
      receipt.commandId = original.commandId
      receipt.sourceId = original.sourceId
      receipt.requestJson = original.requestJson
      receipt.outcome = original.outcome
      const row = page.locator('li').filter({ hasText: receipt.sourceId })
      await expect(row).toHaveCount(1)
      await expect(row).toContainText(receipt.commandId)
      const get = page.waitForResponse(r => r.request().method() === 'GET' &&
        new URL(r.url()).pathname.endsWith('/' + receipt.commandId))
      await row.getByRole('button', { name: 'Mở chứng từ gốc' }).click()
      const response = await get
      expect(response.status()).toBe(200)
      receipt.lookup = await response.json()
      expect(receipt.lookup).toMatchObject({ sourceId: receipt.sourceId, outcomeCode: 'B01E3_W3A_POSTED', replayed: true })
      await expect(page.getByRole('region', { name: 'Kết quả lệnh bán B' })).toContainText(receipt.sourceId)
      expect(receipt.posts).toBe(0)
    }
    expect(receipt.lookups).toBe(1)
    receipt.status = 'PASS'
  } finally { checkpoint() }
})
