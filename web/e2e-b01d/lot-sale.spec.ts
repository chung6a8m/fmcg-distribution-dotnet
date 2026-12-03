import { test, expect } from '@playwright/test'
import { mkdir, writeFile } from 'node:fs/promises'

const d2 = '/api/synthetic/app02d2'
const path = d2 + '/b01d/sales'
const { B01D_SALES_TOKEN: token, B01D_TRIP_ID: trip, B01D_CUSTOMER_ID: customer,
  B01D_MANIFEST_ID: manifest, B01D_SELECTION_ID: selection, B01D_RUN_ID: runId } = process.env

test('Field B lot sale, lost browser response, reload and original-lane replay', async ({ page, request }) => {
  if (!token || !trip || !customer || !manifest || !selection || !runId) throw new Error('Missing owned B01D fixture.')
  const errors: string[] = []
  page.on('pageerror', error => errors.push(error.name))
  const catalogResponse = await request.get(d2 + '/trips/' + trip, { headers: { Authorization: 'Bearer ' + token } })
  expect(catalogResponse.status()).toBe(200)
  const catalog = await catalogResponse.json()
  expect(catalog.lotSaleVerifier).toBe(true)
  expect(catalog.lines).toHaveLength(1)
  expect(catalog.lines[0]).toMatchObject({ tripManifestLineId: manifest, lotTracked: true, availableQuantity: 4 })
  await page.goto('/work/b-sale?trip=' + trip)
  await page.getByLabel('Mã truy cập DEV').evaluate((input: HTMLInputElement, value) => { input.value = value }, token)
  await page.getByRole('button', { name: 'Kết nối', exact: true }).click()
  await expect(page.getByRole('navigation', { name: 'Công việc DEV' })).toBeVisible()
  await expect(page.getByLabel('Chuyến', { exact: true })).toHaveValue(trip)
  await expect(page.getByLabel('Dòng hàng B').locator('option').nth(1)).toContainText('Còn 4 EA · Lô / FEFO')
  await page.getByLabel('Dòng hàng B').selectOption(manifest)
  await page.getByLabel('Khách hàng', { exact: true }).selectOption(customer)
  await page.getByLabel('ShipTo đã chốt').selectOption(selection)
  await page.getByLabel('Số lượng bán').fill('2')
  await page.getByLabel('Tiền mặt đã xác minh').selectOption('B01D-CASH-1')
  const preview = page.waitForResponse(response => response.url().endsWith(d2 + '/b01d/preview') &&
    response.request().method() === 'POST')
  await page.getByRole('button', { name: 'Xem trước giao dịch' }).click()
  expect((await preview).status()).toBe(200)
  await expect(page.getByText('Phải trả 40.000 VND', { exact: true })).toBeVisible()

  let original: unknown
  let posted: { status: string; sourceId: string; replayed: boolean } | undefined
  let drops = 0
  await page.route('**' + path, async route => {
    drops++
    original = route.request().postDataJSON()
    const response = await route.fetch({ maxRetries: 0 })
    expect(response.status()).toBe(200)
    posted = await response.json()
    expect(posted).toMatchObject({ status: 'APPLIED', replayed: false })
    await route.abort('failed')
  }, { times: 1 })
  await page.getByRole('button', { name: 'Ghi bán và giao' }).click()
  await expect(page.getByText(/Chưa rõ kết quả/)).toBeVisible()
  expect(drops).toBe(1)
  expect(posted?.sourceId).toBeTruthy()
  await page.reload()
  await expect(page.getByText('Yêu cầu bán B theo lô — giữ nguyên đường gửi gốc.')).toBeVisible()
  const replayResponse = page.waitForResponse(response => response.url().endsWith(path) &&
    response.request().method() === 'POST')
  await page.getByRole('button', { name: 'Gửi lại cùng yêu cầu', exact: true }).click()
  const replay = await replayResponse
  expect(replay.status()).toBe(200)
  expect(replay.request().postDataJSON()).toEqual(original)
  const replayed = await replay.json()
  expect(replayed).toMatchObject({ status: 'APPLIED', sourceId: posted!.sourceId, replayed: true })
  await expect(page.getByText('Đã ghi bán và giao.', { exact: true })).toBeVisible()
  await expect(page.getByLabel('Dòng hàng B').locator('option').nth(1)).toContainText('Còn 2 EA · Lô / FEFO')
  const lookupResponse = page.waitForResponse(response => response.url().includes(d2 + '/sales/') &&
    response.request().method() === 'GET')
  await page.getByRole('button', { name: 'Mở lại kết quả', exact: true }).click()
  const lookup = await lookupResponse
  expect(lookup.status()).toBe(200)
  const lookedUp = await lookup.json()
  expect(lookedUp).toMatchObject({ status: 'APPLIED', sourceId: posted!.sourceId, replayed: true })
  await expect(page.getByText(posted!.sourceId, { exact: false }).first()).toBeVisible()
  expect(errors).toEqual([])
  const directory = 'test-results/b01d/' + runId
  await mkdir(directory, { recursive: true })
  await writeFile(directory + '/receipt.json', JSON.stringify({ original, posted, replayed, lookedUp, drops }, null, 2))
})
