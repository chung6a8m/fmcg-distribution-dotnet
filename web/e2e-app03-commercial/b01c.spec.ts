import { expect, test, type Page } from '@playwright/test'
import { writeFile } from 'node:fs/promises'
import { join } from 'node:path'

const api = '/api/synthetic/app03/commercial-b'
const a = '/api/synthetic/app03/commercial-a'
const headers = (token: string) => ({ Authorization: 'Bearer ' + token })
type Command = { commandId: string; proposalId?: string; proposalHash?: string }

async function signIn(page: Page, token: string) {
  await page.getByLabel('Mã truy cập DEV').evaluate((input: HTMLInputElement, value) => { input.value = value }, token)
  await page.getByRole('button', { name: 'Kết nối', exact: true }).click()
  await expect(page.getByRole('navigation', { name: 'Công việc DEV' })).toBeVisible()
}

test('B cash-only maker/checker lost ACK, exact replay, and A scope isolation', async ({ page, request }) => {
  const { APP03_SOURCE_TOKEN: sales, APP03_COMMERCIAL_CHECKER_TOKEN: checker,
    APP03_PEER_COMMERCIAL_CHECKER_TOKEN: peer, APP03_B01C_SKU_ID: skuId,
    APP03_EVIDENCE_DIR: folder } = process.env
  if (!sales || !checker || !peer || !skuId || !folder) throw new Error('Missing guarded B commercial fixture')
  const created = await request.post('/api/synthetic/app02c1/customers/save', { headers: headers(sales), data: {
    commandId: crypto.randomUUID(), id: null, version: null,
    code: 'B-CB-' + crypto.randomUUID().slice(0, 8).toUpperCase(), name: 'Khách kiểm chứng giá B',
  } })
  expect(created.status()).toBe(200)
  const customerId = (await created.json()).id as string
  const catalogResponse = await request.get(api, { headers: headers(sales) })
  expect(catalogResponse.status()).toBe(200)
  expect(catalogResponse.headers()['cache-control']).toContain('no-store')
  const catalog = await catalogResponse.json()
  expect(catalog.customers.find((c: { id: string }) => c.id === customerId)?.version).toBe(0)
  expect(catalog.skus.some((s: { id: string }) => s.id === skuId)).toBe(true)
  const from = catalog.asOf as string
  const until = new Date(Date.parse(from) + 7 * 86400000).toISOString()
  await page.goto('/work/commercial-b')
  await signIn(page, sales)
  await expect(page.getByRole('heading', { name: 'Giá bán B — thu đủ tiền', exact: true })).toBeVisible()
  await page.getByLabel('Khách hàng', { exact: true }).selectOption(customerId)
  await page.getByLabel('Hiệu lực từ (UTC)', { exact: true }).fill(from)
  await page.getByLabel('Hiệu lực đến (UTC, không bao gồm)', { exact: true }).fill(until)
  await page.getByLabel('Chế độ thuế', { exact: true }).selectOption('EXCLUSIVE')
  await page.getByLabel('Chiết khấu cố định toàn đơn (VND)', { exact: true }).fill('0')
  await page.getByLabel('Số ngày thanh toán B (phải 0)', { exact: true }).fill('0')
  await page.getByLabel('Tín dụng B (VND, phải 0)', { exact: true }).fill('0')
  await page.getByLabel('SKU 1', { exact: true }).selectOption(skuId)
  await page.getByLabel('Đơn giá VND 1', { exact: true }).fill('21000')
  await page.getByLabel('Thuế suất 1', { exact: true }).fill('0')
  const confirmation = page.getByRole('checkbox', { name: 'Tôi xác nhận nội dung đề xuất.' })
  const submit = page.getByRole('button', { name: 'Lưu đề xuất', exact: true })
  await expect(confirmation).not.toBeChecked()
  await expect(submit).toBeDisabled()
  let proposePosts = 0, approvePosts = 0
  page.on('request', req => {
    if (req.method() !== 'POST') return
    const path = new URL(req.url()).pathname
    if (path === api + '/propose') proposePosts++
    if (path === api + '/approve') approvePosts++
  })
  await page.getByLabel('Số ngày thanh toán B (phải 0)', { exact: true }).fill('7')
  await confirmation.check()
  await submit.click()
  await expect(page.getByText('B chỉ nhận giá VND nguyên dương', { exact: false })).toBeVisible()
  expect(proposePosts).toBe(0)
  await page.getByLabel('Số ngày thanh toán B (phải 0)', { exact: true }).fill('0')
  await confirmation.check()
  let proposalCommand: Command | undefined, proposalId = ''
  await page.route(url => url.pathname === api + '/propose', async route => {
    proposalCommand = route.request().postDataJSON()
    const result = await route.fetch({ maxRetries: 0 })
    expect(result.status()).toBe(200)
    proposalId = (await result.json()).id
    await route.abort()
  }, { times: 1 })
  await submit.click()
  await expect(page.getByText('Chưa rõ kết quả. Tra cứu hoặc gửi lại nguyên yêu cầu, không tạo mã mới.')).toBeVisible()
  await page.reload()
  const pending = page.getByText('Yêu cầu chưa xác định:', { exact: false })
  await expect(pending).toContainText(proposalCommand!.commandId)
  expect((await request.get(a + '/commands/' + proposalCommand!.commandId, { headers: headers(sales) })).status()).toBe(404)
  await page.goto('/work/commercial-a')
  await expect(page.getByRole('heading', { name: 'Giá và điều khoản A', exact: true })).toBeVisible()
  await expect(pending).toHaveCount(0)
  await page.goto('/work/commercial-b')
  await expect(pending).toContainText(proposalCommand!.commandId)
  const replayResponse = page.waitForResponse(r => new URL(r.url()).pathname === api + '/propose' && r.request().method() === 'POST')
  await page.getByRole('button', { name: 'Gửi lại yêu cầu gốc', exact: true }).click()
  const replay = await replayResponse
  expect(replay.request().postDataJSON()).toEqual(proposalCommand)
  expect(await replay.json()).toMatchObject({ id: proposalId, code: 'APPLIED', replayed: true })
  await expect(pending).toHaveCount(0)
  expect(proposePosts).toBe(2)
  const checkerCatalog = await request.get(api, { headers: headers(checker) })
  expect(checkerCatalog.status()).toBe(200)
  const proposal = (await checkerCatalog.json()).proposals.find((p: { id: string }) => p.id === proposalId)
  expect(proposal).toMatchObject({ planId: null, input: { customerId, termsDays: 0, creditCap: '0',
    taxMode: 'EXCLUSIVE', orderDiscount: '0', quotes: [{ skuId, unitPrice: '21000', taxRate: '0' }] } })
  const peerCatalog = await request.get(api, { headers: headers(peer) })
  expect(peerCatalog.status()).toBe(200)
  expect((await peerCatalog.json()).proposals.some((p: { id: string }) => p.id === proposalId)).toBe(false)
  await page.getByRole('button', { name: 'Đổi danh tính', exact: true }).click()
  await page.goto('/work/commercial-b')
  await signIn(page, checker)
  await page.getByLabel('Chọn đề xuất để xem chi tiết').selectOption(proposalId)
  const approve = page.getByRole('button', { name: 'Phê duyệt chính sách', exact: true })
  const approveConfirmed = page.getByRole('checkbox', { name: 'Tôi đã đối chiếu toàn bộ đề xuất này.' })
  await expect(approveConfirmed).not.toBeChecked()
  await expect(approve).toBeDisabled()
  await approveConfirmed.check()
  let approvalCommand: Command | undefined, planId = ''
  await page.route(url => url.pathname === api + '/approve', async route => {
    approvalCommand = route.request().postDataJSON()
    expect(approvalCommand).toMatchObject({ proposalId, proposalHash: proposal.hash, confirmed: true })
    const result = await route.fetch({ maxRetries: 0 })
    expect(result.status()).toBe(200)
    planId = (await result.json()).id
    await route.abort()
  }, { times: 1 })
  await approve.click()
  await expect(page.getByText('Chưa rõ kết quả. Tra cứu hoặc gửi lại nguyên yêu cầu, không tạo mã mới.')).toBeVisible()
  await page.reload()
  await expect(pending).toContainText(approvalCommand!.commandId)
  const lookupResponse = page.waitForResponse(r => new URL(r.url()).pathname === api + '/commands/' + approvalCommand!.commandId)
  await page.getByRole('button', { name: 'Tra cứu kết quả', exact: true }).click()
  expect(await (await lookupResponse).json()).toMatchObject({ id: planId, code: 'APPLIED', replayed: true })
  await expect(pending).toHaveCount(0)
  await page.getByLabel('Chọn đề xuất để xem chi tiết').selectOption(proposalId)
  // Both the workspace shell and the commercial section have this region
  // name. Assert the exact selected approval's Plan ID in its details.
  const details = page.locator('section[aria-label="Giá bán B — thu đủ tiền"]')
  await expect(details).toHaveCount(1)
  await expect(details.locator('dt').filter({ hasText: /^Plan ID$/ }).locator('+ dd')).toHaveText(planId)
  await expect(details).toContainText('Đang hiệu lực')
  await expect(approve).toHaveCount(0)
  expect(approvePosts).toBe(1)
  await writeFile(join(folder, 'commercial-b-browser.json'), JSON.stringify({ customerId, skuId,
    proposalCommand, proposalId, proposalHash: proposal.hash, approvalCommand, planId, proposePosts, approvePosts }, null, 2))
})
