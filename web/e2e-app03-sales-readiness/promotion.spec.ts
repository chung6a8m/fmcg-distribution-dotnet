import { expect, test } from '@playwright/test'
import { writeFile } from 'node:fs/promises'
import { join } from 'node:path'

const api = '/api/synthetic/app03/goods-receipts/sales-readiness'

test('A stock preparation recovers the exact committed original after losing its ACK', async ({ page }) => {
  const token = process.env.APP03_RECEIVER_TOKEN
  const folder = process.env.APP03_EVIDENCE_DIR
  const readinessId = process.env.APP03_SR_READINESS_ID
  const tripId = process.env.APP03_B01A_TRIP_ID
  if (!token || !folder || !readinessId || !tripId) throw new Error('Missing guarded SR browser configuration')
  await page.goto('/work/goods-receipts')
  await page.getByLabel('Mã truy cập DEV').evaluate((input: HTMLInputElement, value) => { input.value = value }, token)
  await page.getByRole('button', { name: 'Kết nối', exact: true }).click()
  await page.getByRole('navigation', { name: 'Công việc DEV' }).getByRole('link', { name: 'Nhập hàng', exact: true }).click()
  await page.getByRole('button', { name: 'Kiểm tra chuẩn bị bán A', exact: true }).click()
  const row = page.getByRole('table', { name: 'Điều kiện chuẩn bị bán A' }).getByRole('row').filter({ hasText: readinessId })
  await expect(row).toContainText('Đạt kiểm tra trước / Chưa mở bán')
  await row.getByRole('button', { name: 'Chọn chuẩn bị' }).click()
  const confirm = page.getByRole('checkbox', { name: 'Xác nhận chuẩn bị tồn A theo số liệu trên' })
  const submit = page.getByRole('button', { name: 'Chuẩn bị tồn A', exact: true })
  await expect(confirm).not.toBeChecked()
  await expect(submit).toBeDisabled()
  await confirm.check()
  let original: { commandId: string; readinessId: string } | undefined
  let id = ''
  let posts = 0
  page.on('request', req => {
    if (req.method() === 'POST' && new URL(req.url()).pathname === api) posts++
  })
  // Only the original POST is intercepted; it reaches the real API/SQL once.
  await page.route(url => url.pathname === api, async route => {
    if (route.request().method() !== 'POST') { await route.continue(); return }
    original = route.request().postDataJSON()
    expect(original?.readinessId).toBe(readinessId)
    const committed = await route.fetch({ maxRetries: 0 })
    expect(committed.status()).toBe(200)
    const outcome = await committed.json()
    expect(outcome.code).toBe('APPLIED')
    id = outcome.id
    expect(id).toBeTruthy()
    await route.abort()
  }, { times: 1 })
  await submit.click()
  await expect(page.getByText('Chưa rõ kết quả chuẩn bị bán A.', { exact: false })).toBeVisible()
  await page.reload()
  const pending = page.getByRole('region', { name: 'Khôi phục chuẩn bị bán A' })
  await expect(pending).toContainText(original!.commandId)
  const replayResponse = page.waitForResponse(r => new URL(r.url()).pathname === api && r.request().method() === 'POST')
  await pending.getByRole('button', { name: 'Gửi lại đúng yêu cầu chuẩn bị bán A' }).click()
  const response = await replayResponse
  expect(response.status()).toBe(200)
  expect(response.request().postDataJSON()).toEqual(original)
  expect(await response.json()).toMatchObject({ code: 'APPLIED', id, replayed: true })
  await expect(pending).toHaveCount(0)
  await expect(page.getByText('Đã chuẩn bị tồn cho A;', { exact: false })).toBeVisible()
  await page.getByRole('button', { name: 'Kiểm tra chuẩn bị bán A', exact: true }).click()
  await expect(page.getByRole('table', { name: 'Điều kiện chuẩn bị bán A' }).getByRole('row').filter({ hasText: id }))
    .toContainText('Đã chuẩn bị tồn A / Cần chính sách thương mại')
  expect(posts).toBe(2)
  const bApi = '/api/synthetic/app02c3/b-readiness'
  const bRequests: string[] = []
  page.on('request', req => {
    if (new URL(req.url()).pathname === bApi) bRequests.push(req.method())
  })
  const region = page.getByRole('region', { name: 'Kiểm tra chuẩn bị bán B' })
  await region.getByLabel('Kho kiểm tra B').selectOption({ label: 'SR-BROWSER-WH' })
  await region.getByRole('button', { name: 'Tải chuyến kiểm tra B', exact: true }).click()
  await region.getByLabel('Chuyến kiểm tra B').selectOption(tripId)
  const bResponse = page.waitForResponse(r => new URL(r.url()).pathname === bApi)
  await region.getByRole('button', { name: 'Kiểm tra chuẩn bị bán B', exact: true }).click()
  const br = await bResponse
  expect(br.status()).toBe(200)
  const bPrecheck = await br.json()
  expect(bPrecheck).toMatchObject({ tripId, tripState: 'CURRENT_PREPARED', bWriteEnabled: false })
  expect(bPrecheck.pairs).toHaveLength(1)
  const pair = bPrecheck.pairs[0]
  expect(pair).toMatchObject({ readinessId, transitionId: id, vehicleOpening: 'MISSING', status: 'BLOCKED',
    reasons: ['VEHICLE_OPENING_REQUIRED'] })
  expect([Number(pair.quantity), Number(pair.value), Number(pair.poolQuantity), Number(pair.allocated),
    Number(pair.poolFree), Number(pair.eligibleFree)]).toEqual([2, 20000, 2, 0, 2, 2])
  expect(pair.lots).toHaveLength(1)
  expect(pair.lots[0].code).toBe('SR-BROWSER-LOT')
  expect(Number(pair.lots[0].eligibleQuantity)).toBe(2)
  await expect(region.getByRole('table', { name: 'Điều kiện chuẩn bị bán B' })).toContainText('SR-BROWSER-LOT')
  await expect(region).toContainText('Xe chưa có số dư mở đầu cho SKU.')
  expect(bRequests).toEqual(['GET'])
  await writeFile(join(folder, 'sales-readiness-browser.json'), JSON.stringify({ original, id, posts, bPrecheck, bRequests }, null, 2))
})
