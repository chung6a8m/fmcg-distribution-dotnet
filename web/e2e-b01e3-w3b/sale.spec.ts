import { expect, test } from '@playwright/test'
import { renameSync, writeFileSync, readFileSync, existsSync } from 'node:fs'
import { join } from 'node:path'

const api = '/api/synthetic/app03/b-cash'
test('W3B actual cash sale: lost ACK, journal lookup and fresh-browser history', async ({ page }) => {
  const { APP02C1_RUN_ID: runId, B01W3B_DIR: directory, B01W3B_PHASE: phase,
    B01W3B_TENANT: tenant, B01W3B_TRIP: trip, B01W3B_CUSTOMER: customer,
    B01W3B_SELECTION: selection, B01W3B_SNAPSHOT: snapshot, B01W3B_SKU: sku,
    B01W3B_MANIFEST: manifest, B01W3B_TOKEN: token, B01W3B_ACTOR: actor } = process.env
  if (!runId || !directory || !phase || !tenant || !trip || !customer || !selection ||
      !snapshot || !sku || !manifest || !token || !actor) throw new Error('W3B signed context required')
  const file = join(directory, phase + '-' + tenant + '.json')
  const receipt = { runId, tenant, phase, trip, customer, selection, snapshot, sku, manifest,
    commandId: '', sourceId: '', requestJson: '', posts: 0, lookups: 0,
    outcome: null as unknown, lookup: null as unknown, replayJson: '', replay: null as unknown,
    guards: { malformed: false, offline: false, countReset: false, explicitReplay: false, liveRevoked: false },
    revokedStatus: 0, status: 'INCOMPLETE_OR_FAILED' }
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
      const key = 'app03.w3b.original.v1.' + JSON.stringify([runId, tenant, actor])
      // Only the test harness clears its own deliberately malformed fixture.
      const malformed = '{"broken":'
      await page.evaluate(([k, v]) => localStorage.setItem(k, v), [key, malformed])
      await page.reload()
      await expect(page.getByText('Không thể bảo toàn hồ sơ lệnh gốc.', { exact: false })).toBeVisible()
      await expect(sale).toBeDisabled()
      expect(await page.evaluate(k => localStorage.getItem(k), key)).toBe(malformed)
      expect(receipt.posts).toBe(0)
      receipt.guards.malformed = true
      await page.evaluate(k => localStorage.removeItem(k), key)
      await page.reload()
      async function fillSale() {
        await page.getByLabel('Địa chỉ giao B đã gắn').selectOption(snapshot!)
        await page.getByLabel('Dòng hàng B theo lô').selectOption(manifest!)
        await page.getByLabel('Số lượng bán (EA)').fill('2')
      }
      await fillSale()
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
      await expect(sale).toBeEnabled()
      await page.context().setOffline(true)
      await expect(page.getByText('Ngoại tuyến: không ghi bán hoặc gửi lại lệnh.', { exact: true })).toBeVisible()
      await expect(sale).toHaveCount(0)
      expect(receipt.posts).toBe(0)
      receipt.guards.offline = true
      await page.context().setOffline(false)
      await fillSale()
      await cash.fill('40000')
      await expect(confirm).not.toBeChecked()
      await expect(sale).toBeDisabled()
      receipt.guards.countReset = true
      await confirm.check()
      checkpoint()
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
      expect(receipt.posts).toBe(1)
      // A second real lost ACK on explicit replay preserves the same journal,
      // allowing independent GET recovery afterwards without fabricating storage.
      await page.route('**' + api + '/sales', async route => {
        receipt.replayJson = route.request().postData()!
        expect(receipt.replayJson).toBe(receipt.requestJson)
        const response = await route.fetch()
        expect(response.status()).toBe(200)
        receipt.replay = await response.json()
        expect(receipt.replay).toMatchObject({ sourceId: receipt.sourceId,
          status: 'APPLIED', outcomeCode: 'B01E3_W3A_POSTED', replayed: true })
        checkpoint()
        await route.abort()
      }, { times: 1 })
      await region.getByRole('button', { name: 'Gửi lại đúng lệnh bán gốc' }).click()
      await expect.poll(() => receipt.replay).not.toBeNull()
      await expect(region.getByRole('button', { name: 'Tra cứu lệnh bán gốc' })).toBeEnabled()
      expect(await page.evaluate(k => localStorage.getItem(k), key)).toBe(receipt.requestJson)
      expect(receipt.posts).toBe(2)
      receipt.guards.explicitReplay = true
      const get = page.waitForResponse(r => r.request().method() === 'GET' &&
        new URL(r.url()).pathname.endsWith('/' + receipt.commandId))
      await region.getByRole('button', { name: 'Tra cứu lệnh bán gốc' }).click()
      const response = await get
      expect(response.status()).toBe(200)
      receipt.lookup = await response.json()
      expect(receipt.lookup).toMatchObject({ sourceId: receipt.sourceId, outcomeCode: 'B01E3_W3A_POSTED', replayed: true })
      await expect(region).toHaveCount(0)
      await expect(page.getByRole('region', { name: 'Kết quả lệnh bán B' })).toContainText(receipt.sourceId)
      expect(receipt.posts).toBe(2)
      expect(await page.evaluate(k => localStorage.getItem(k), key)).toBeNull()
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
      // Hold the actual second outcome lookup until the C# scratch harness
      // has revoked the live Sales grant. No mocked denial or credential change.
      await page.route('**' + api + '/sales/' + trip + '/' + encodeURIComponent(actor) + '/' + receipt.commandId,
        async route => {
          writeFileSync(join(directory, 'revoke-ready-' + tenant), 'LOOKUP')
          await expect.poll(() => existsSync(join(directory, 'revoke-done-' + tenant))).toBe(true)
          const denied = await route.fetch()
          receipt.revokedStatus = denied.status()
          checkpoint()
          await route.fulfill({ response: denied })
        }, { times: 1 })
      const denied = page.waitForResponse(r => r.request().method() === 'GET' &&
        new URL(r.url()).pathname.endsWith('/' + receipt.commandId))
      await row.getByRole('button', { name: 'Mở chứng từ gốc' }).click()
      expect((await denied).status()).toBe(403)
      await expect(page.getByRole('heading', { name: 'Bán B tiền mặt', exact: true })).toHaveCount(0)
      await expect(page.getByRole('region', { name: 'Kết quả lệnh bán B' })).toHaveCount(0)
      receipt.guards.liveRevoked = true
      expect(receipt.posts).toBe(0)
    }
    expect(receipt.lookups).toBe(phase === 'sell' ? 1 : 2)
    receipt.status = 'PASS'
  } finally { checkpoint() }
})
