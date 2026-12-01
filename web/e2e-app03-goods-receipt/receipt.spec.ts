import { expect, test } from '@playwright/test'
import { writeFile } from 'node:fs/promises'
import { join } from 'node:path'

const receipt = '/api/synthetic/app03/goods-receipts'

test('receipt recovers a real committed lost ACK and rejects an inconsistent lookup envelope', async ({ page, request }) => {
  const token = process.env.APP03_RECEIVER_TOKEN
  const folder = process.env.APP03_EVIDENCE_DIR
  if (!token || !folder) throw new Error('Missing guarded receipt browser configuration')
  const response = await request.get(receipt + '/catalog', { headers: { Authorization: 'Bearer ' + token } })
  expect(response.status()).toBe(200)
  const catalog = await response.json() as { pairs: { warehouseId: string; warehouseCode: string; skuId: string; skuCode: string }[] }
  const pair = catalog.pairs.find(p => p.warehouseCode === 'C2-MAIN' && p.skuCode === 'R-05')
  expect(pair).toBeDefined()

  await page.goto('/work/goods-receipts')
  await page.getByLabel('Mã truy cập DEV').evaluate((input: HTMLInputElement, value) => { input.value = value }, token)
  await page.getByRole('button', { name: 'Kết nối', exact: true }).click()
  await page.getByRole('navigation', { name: 'Công việc DEV' }).getByRole('link', { name: 'Nhập hàng', exact: true }).click()
  await page.getByLabel('Mã chứng từ nguồn').fill('GR-BROWSER-ACK')
  await page.getByLabel('Kho nhận').selectOption(pair!.warehouseId)
  await page.getByLabel('SKU dòng 1').selectOption(pair!.skuId)
  await page.getByLabel('Số lượng dòng 1').fill('1')
  await page.getByLabel('Lô dòng 1').fill('GR-BROWSER')
  await page.getByLabel('Hạn dùng dòng 1').fill('2026-11-30')
  await page.getByLabel('Đơn giá vốn dòng 1').fill('12400')
  const confirmed = page.getByRole('checkbox', { name: 'Đã kiểm đếm và thực nhận' })
  const submit = page.getByRole('button', { name: 'Ghi phiếu nhập' })
  await expect(confirmed).not.toBeChecked()
  await expect(submit).toBeDisabled()
  await confirmed.check()
  let commandId = ''
  let sourceId = ''
  let postCount = 0
  page.on('request', req => {
    if (req.method() === 'POST' && new URL(req.url()).pathname === receipt + '/post') postCount++
  })
  await page.route('**' + receipt + '/post', async route => {
    commandId = route.request().postDataJSON().commandId
    const committed = await route.fetch({ maxRetries: 0 })
    expect(committed.status()).toBe(200)
    const result = await committed.json()
    expect(result.code).toBe('APPLIED')
    sourceId = result.id
    expect(sourceId).toBeTruthy()
    await route.abort()
  }, { times: 1 })
  await submit.click()
  await expect(page.getByText('Chưa rõ kết quả ghi phiếu.', { exact: false })).toBeVisible()
  await page.reload()
  const pending = page.getByRole('region', { name: 'Khôi phục yêu cầu' })
  await expect(pending).toContainText(commandId)
  const lookup = page.getByRole('button', { name: 'Tra cứu kết quả' })
  // Actual API returns the payload-bound APPLIED. Inject only an inconsistent
  // transport status and require the UI to retain pending, not report success.
  let injectedLookup = false
  await page.route(url => url.pathname === receipt + '/commands/' + commandId && url.searchParams.has('hash'), async route => {
    const committed = await route.fetch({ maxRetries: 0 })
    expect(committed.status()).toBe(200)
    injectedLookup = true
    await route.fulfill({ response: committed, status: 409 })
  }, { times: 1 })
  await lookup.click()
  await expect(page.getByText('Chưa rõ kết quả ghi phiếu.', { exact: false })).toBeVisible()
  expect(injectedLookup).toBe(true)
  await expect(lookup).toBeEnabled()
  await expect(pending).toContainText(commandId)
  await expect(page.getByText('Đã ghi phiếu nhập hàng vào cơ sở dữ liệu.')).toHaveCount(0)
  await lookup.click()
  await expect(page.getByText('Đã ghi phiếu nhập hàng vào cơ sở dữ liệu.')).toBeVisible()
  await expect(pending).toHaveCount(0)
  const history = page.getByRole('table', { name: 'Lịch sử phiếu nhập' })
  await expect(history.getByRole('row').filter({ hasText: 'GR-BROWSER-ACK' })).toHaveCount(1)
  await expect(page.getByRole('region', { name: 'Chi tiết phiếu nhập' })).toContainText(sourceId)
  expect(postCount).toBe(1)
  await writeFile(join(folder, 'receipt-browser.json'), JSON.stringify({ commandId, sourceId, postCount,
    inconsistentLookupRetainedPending: true, payloadBoundRecovery: true }, null, 2))
})

test('prepare self-created catalog pair, recover readiness ACK, and post the first receipt', async ({ page, request }) => {
  const token = process.env.APP03_RECEIVER_TOKEN
  const folder = process.env.APP03_EVIDENCE_DIR
  if (!token || !folder) throw new Error('Missing guarded receipt browser configuration')
  const response = await request.get(receipt + '/readiness', { headers: { Authorization: 'Bearer ' + token } })
  expect(response.status()).toBe(200)
  const catalog = await response.json() as {
    warehouses: { id: string; code: string; version: string }[]
    skus: { id: string; code: string; baseUom: string }[]
  }
  const warehouse = catalog.warehouses.find(w => w.code === 'WH-LIFECYCLE-02')!
  const sku = catalog.skus.find(s => s.code === 'SKU-LIFECYCLE-01')!
  expect(warehouse).toBeDefined()
  expect(sku).toBeDefined()
  await page.goto('/work/goods-receipts')
  await page.getByLabel('Mã truy cập DEV').evaluate((input: HTMLInputElement, value) => { input.value = value }, token)
  await page.getByRole('button', { name: 'Kết nối', exact: true }).click()
  await page.getByRole('navigation', { name: 'Công việc DEV' }).getByRole('link', { name: 'Nhập hàng', exact: true }).click()
  await page.getByLabel('Kho tự tạo').selectOption(warehouse.id)
  await page.getByLabel('SKU tự tạo').selectOption(sku.id)
  await page.getByLabel('Bước số lượng cơ sở').fill('0.5')
  const confirm = page.getByRole('checkbox', { name: 'Xác nhận cặp kho/SKU thực sự trống, tồn đầu 0/0' })
  const prepare = page.getByRole('button', { name: 'Chuẩn bị nhận hàng', exact: true })
  await expect(confirm).not.toBeChecked()
  await expect(prepare).toBeDisabled()
  await confirm.check()
  let original: unknown
  let readyId = ''
  let preparePosts = 0
  page.on('request', req => {
    if (req.method() === 'POST' && new URL(req.url()).pathname === receipt + '/readiness') preparePosts++
  })
  await page.route(url => url.pathname === receipt + '/readiness', async route => {
    expect(route.request().method()).toBe('POST')
    original = route.request().postDataJSON()
    const committed = await route.fetch({ maxRetries: 0 })
    expect(committed.status()).toBe(200)
    const result = await committed.json()
    expect(result.code).toBe('APPLIED')
    readyId = result.id
    expect(readyId).toBeTruthy()
    await route.abort()
  }, { times: 1 })
  await prepare.click()
  await expect(page.getByText('Chưa rõ kết quả chuẩn bị.', { exact: false })).toBeVisible()
  await page.reload()
  const recovered = page.waitForResponse(r => new URL(r.url()).pathname === receipt + '/readiness' && r.request().method() === 'POST')
  await page.getByRole('button', { name: 'Gửi lại đúng yêu cầu chuẩn bị' }).click()
  const replay = await recovered
  expect(replay.status()).toBe(200)
  expect(replay.request().postDataJSON()).toEqual(original)
  expect(await replay.json()).toMatchObject({ code: 'APPLIED', id: readyId, replayed: true })
  await expect(page.getByText('Đã chuẩn bị tồn đầu 0/0.', { exact: false })).toBeVisible()
  const stock = page.getByRole('table', { name: 'Tồn kho' })
  const stockRow = stock.getByRole('row').filter({ hasText: warehouse.code }).filter({ hasText: sku.code })
  await expect(stockRow).toContainText('Sẵn sàng nhập / Chưa mở bán')
  await expect(stockRow).toContainText('Không áp dụng')
  const readyResponse = await request.get(receipt + '/catalog', { headers: { Authorization: 'Bearer ' + token } })
  expect(readyResponse.status()).toBe(200)
  const readyPair = (await readyResponse.json()).pairs.find((p: { warehouseId: string; skuId: string }) =>
    p.warehouseId === warehouse.id && p.skuId === sku.id)
  expect(readyPair.receiveOnly).toBe(true)
  expect(Number(readyPair.quantity)).toBe(0)
  expect(Number(readyPair.value)).toBe(0)
  expect(Number(readyPair.step)).toBe(0.5)
  expect(preparePosts).toBe(2)
  const precheck = receipt + '/sales-readiness'
  const unauthorized = await request.get(precheck)
  expect(unauthorized.status()).toBe(401)
  const before = await request.get(precheck, { headers: { Authorization: 'Bearer ' + token } })
  expect(before.status()).toBe(200)
  expect(before.headers()['cache-control']).toContain('no-store')
  const beforeRow = (await before.json()).pairs.find((p: { readinessId: string }) => p.readinessId === readyId)
  expect(beforeRow).toMatchObject({ status: 'BLOCKED', reasons: ['NO_RECEIPT_STOCK'], receiptLines: 0 })
  expect(Number(beforeRow.quantity)).toBe(0)
  expect(Number(beforeRow.value)).toBe(0)
  await page.getByLabel('Mã chứng từ nguồn').fill('GR-SELF-CATALOG-01')
  await page.getByLabel('Kho nhận').selectOption(warehouse.id)
  await page.getByLabel('SKU dòng 1').selectOption(sku.id)
  await page.getByLabel('Số lượng dòng 1').fill('2.5')
  await page.getByLabel('Lô dòng 1').fill('GR-SELF-LOT')
  await page.getByLabel('Hạn dùng dòng 1').fill('2026-11-30')
  await page.getByLabel('Đơn giá vốn dòng 1').fill('12000')
  await page.getByRole('checkbox', { name: 'Đã kiểm đếm và thực nhận' }).check()
  const posted = page.waitForResponse(r => new URL(r.url()).pathname === receipt + '/post' && r.request().method() === 'POST')
  await page.getByRole('button', { name: 'Ghi phiếu nhập' }).click()
  const receiptResponse = await posted
  expect(receiptResponse.status()).toBe(200)
  const result = await receiptResponse.json()
  expect(result.code).toBe('APPLIED')
  await expect(page.getByText('Đã ghi phiếu nhập hàng vào cơ sở dữ liệu.')).toBeVisible()
  await expect(page.getByRole('table', { name: 'Lịch sử phiếu nhập' }).getByRole('row').filter({ hasText: 'GR-SELF-CATALOG-01' })).toHaveCount(1)
  await expect(page.getByRole('region', { name: 'Chi tiết phiếu nhập' })).toContainText(result.id)
  const checked = page.waitForResponse(r => new URL(r.url()).pathname === precheck && r.request().method() === 'GET')
  await page.getByRole('button', { name: 'Kiểm tra chuẩn bị bán A', exact: true }).click()
  const after = await checked
  expect(after.status()).toBe(200)
  const afterRow = (await after.json()).pairs.find((p: { readinessId: string }) => p.readinessId === readyId)
  expect(afterRow).toMatchObject({ status: 'PRECHECK_PASSED', reasons: [], receiptLines: 1 })
  expect(Number(afterRow.quantity)).toBe(2.5)
  expect(Number(afterRow.value)).toBe(30000)
  await expect(page.getByRole('table', { name: 'Điều kiện chuẩn bị bán A' })).toContainText('Đạt kiểm tra trước / Chưa mở bán')
  await expect(stockRow).toContainText('Sẵn sàng nhập / Chưa mở bán')
  const repeated = await request.get(precheck, { headers: { Authorization: 'Bearer ' + token } })
  expect(repeated.status()).toBe(200)
  expect((await repeated.json()).pairs.find((p: { readinessId: string }) => p.readinessId === readyId)).toEqual(afterRow)
  await writeFile(join(folder, 'sales-readiness-precheck-browser.json'), JSON.stringify({ beforeRow, afterRow, readOnly: true }, null, 2))
  await writeFile(join(folder, 'receipt-readiness-browser.json'), JSON.stringify({
    original, readyId, preparePosts, readyPair, sourceId: result.id,
    receiptCommandId: receiptResponse.request().postDataJSON().commandId
  }, null, 2))
})
