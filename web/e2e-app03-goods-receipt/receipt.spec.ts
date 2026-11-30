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
