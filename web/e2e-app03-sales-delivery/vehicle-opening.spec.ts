import { expect, test } from '@playwright/test'
import { writeFile } from 'node:fs/promises'
import { join } from 'node:path'

const api = '/api/synthetic/app02c3'
const opening = api + '/open-a-vehicle'

test('explicit vehicle preparation retains the original after losing its ACK', async ({ page, context }) => {
  const { APP03_RECEIVER_TOKEN: token, APP03_EVIDENCE_DIR: folder,
    APP03_01C_ORDER_ID: order, APP03_01C_TRIP_ID: trip, APP03_01C_RIGHT_ID: right } = process.env
  if (!token || !folder || !order || !trip || !right) throw new Error('Missing 01C browser scope')
  const path = '/work/load?trip=' + trip + '&order=' + order
  await page.goto(path)
  await page.getByLabel('Mã truy cập DEV').evaluate((input: HTMLInputElement, value) => { input.value = value }, token)
  await page.getByRole('button', { name: 'Kết nối', exact: true }).click()
  await page.getByRole('navigation', { name: 'Công việc DEV' }).waitFor()
  await page.goto(path)
  const panel = page.getByRole('region', { name: 'Lập đợt nạp' })
  const confirm = panel.getByRole('checkbox', { name: 'Xác nhận xe không có tồn đầu SKU này' })
  const submit = panel.getByRole('button', { name: 'Chuẩn bị tồn xe 0/0', exact: true })
  await expect(confirm).not.toBeChecked()
  await expect(submit).toBeDisabled()
  await expect(panel.getByRole('button', { name: 'Nạp hàng', exact: true })).toBeDisabled()
  await confirm.check()
  let original: { commandId: string; tripId: string; rightId: string; confirmed: boolean } | undefined
  let posts = 0
  let loadPosts = 0
  page.on('request', req => {
    if (req.method() === 'POST' && new URL(req.url()).pathname === opening) posts++
    if (req.method() === 'POST' && new URL(req.url()).pathname === api + '/load') loadPosts++
  })
  await page.route(url => url.pathname === opening, async route => {
    original = route.request().postDataJSON()
    expect(original).toMatchObject({ tripId: trip, rightId: right, confirmed: true })
    const committed = await route.fetch({ maxRetries: 0 })
    expect(committed.status()).toBe(200)
    expect(await committed.json()).toMatchObject({ status: 'APPLIED', outcomeCode: 'A_VEHICLE_OPENED', sourceId: null })
    await route.abort()
  }, { times: 1 })
  await submit.click()
  await expect(page.getByText('Chưa rõ kết quả chuẩn bị xe. Hãy tra cứu yêu cầu gốc.')).toBeVisible()
  await page.reload()
  await expect(panel.getByText(original!.commandId, { exact: false })).toBeVisible()
  const lookup = panel.getByRole('button', { name: 'Tra cứu kết quả chuẩn bị xe', exact: true })
  await context.setOffline(true)
  await expect(lookup).toBeDisabled()
  await context.setOffline(false)
  const lookupResponse = page.waitForResponse(r => new URL(r.url()).pathname === api + '/trips/' + trip + '/commands/' + original!.commandId)
  await lookup.click()
  const recovered = await lookupResponse
  expect(recovered.status()).toBe(200)
  expect(await recovered.json()).toMatchObject({ status: 'APPLIED', outcomeCode: 'A_VEHICLE_OPENED', replayed: true })
  await expect(page.getByText('Đã chuẩn bị tồn xe 0/0; chưa nạp hàng.', { exact: false })).toBeVisible()
  await expect(submit).toHaveCount(0)
  await expect(panel.getByLabel('Số lượng nạp dòng 1')).toBeVisible()
  expect(posts).toBe(1)
  expect(loadPosts).toBe(0)
  await writeFile(join(folder, 'vehicle-opening.json'), JSON.stringify({ original, posts, loadPosts, recovered: true, offlineBlocked: true }, null, 2))
})
