import { expect, test, type Page } from '@playwright/test'
import { writeFile } from 'node:fs/promises'
import { join } from 'node:path'

const api = '/api/synthetic/app03/commercial-a'
const c1 = '/api/synthetic/app02c1'
const c2 = '/api/synthetic/app02c2'
const headers = (token: string) => ({ Authorization: 'Bearer ' + token })
type ProposalCommand = {
  commandId: string; customerId: string; expectedVersion: number; effectiveFromUtc: string; effectiveUntilUtc: string
  taxMode: string; orderDiscount: string; termsDays: number; creditCap: string; confirmed: boolean
  quotes: { skuId: string; unitPrice: string; taxRate: string }[]
}
type ApprovalCommand = { commandId: string; proposalId: string; proposalHash: string; confirmed: boolean }
type Proposal = { id: string; maker: string; hash: string; input: ProposalCommand; planId: string | null; checker: string | null }
type Catalog = { asOf: string; customers: { id: string; code: string; name: string; version: number }[]
  skus: { id: string; code: string; name: string; baseUom: string }[]; proposals: Proposal[] }

async function signIn(page: Page, token: string) {
  await page.getByLabel('Mã truy cập DEV').evaluate((input: HTMLInputElement, value) => { input.value = value }, token)
  await page.getByRole('button', { name: 'Kết nối', exact: true }).click()
  await expect(page.getByRole('navigation', { name: 'Công việc DEV' })).toBeVisible()
}

async function switchIdentity(page: Page, token: string) {
  await page.getByRole('button', { name: 'Đổi danh tính', exact: true }).click()
  await page.goto('/work/commercial-a')
  await signIn(page, token)
}

test('commercial proposal and independent approval survive lost ACKs and unlock the existing A Confirm', async ({ page, context, request }) => {
  const { APP03_SOURCE_TOKEN: sales, APP03_RECEIVER_TOKEN: warehouse,
    APP03_COMMERCIAL_CHECKER_TOKEN: checker, APP03_PEER_COMMERCIAL_CHECKER_TOKEN: peer,
    APP03_COMMERCIAL_SKU_ID: skuId, APP03_COMMERCIAL_TRIP_ID: tripId, APP03_EVIDENCE_DIR: folder } = process.env
  if (!sales || !warehouse || !checker || !peer || !skuId || !tripId || !folder)
    throw new Error('Missing guarded commercial browser configuration')

  // Reuse a runner-prepared A SKU, with a separate customer so the browser does
  // not supersede the API verifier's plan or alter an existing Confirm snapshot.
  const customerResponse = await request.post(c1 + '/customers/save', { headers: headers(sales), data: {
    commandId: crypto.randomUUID(), id: null, version: null,
    code: 'CB-' + crypto.randomUUID().slice(0, 8).toUpperCase(), name: 'Khách kiểm chứng thương mại qua trình duyệt',
  } })
  expect(customerResponse.status()).toBe(200)
  const customerResult = await customerResponse.json()
  expect(customerResult.code).toBe('APPLIED')
  const customerId = customerResult.id as string
  const shipToResponse = await request.post(c1 + '/ship-to-selections', { headers: headers(sales), data: {
    commandId: crypto.randomUUID(), customerId, outletId: null, registeredId: null, revision: null,
    address: { country: 'VN', region: 'HCM', locality: 'Khu vực DEV', line: 'Địa chỉ kiểm chứng 01B', recipient: 'Khách DEV' },
  } })
  expect(shipToResponse.status()).toBe(200)
  const shipToResult = await shipToResponse.json()
  expect(shipToResult.code).toBe('APPLIED')
  const shipToId = shipToResult.id as string
  const catalogResponse = await request.get(api, { headers: headers(sales) })
  expect(catalogResponse.status()).toBe(200)
  expect(catalogResponse.headers()['cache-control']).toContain('no-store')
  const catalog = await catalogResponse.json() as Catalog
  const customer = catalog.customers.find(row => row.id === customerId)!
  const sku = catalog.skus.find(row => row.id === skuId)!
  expect(customer?.version).toBe(0)
  expect(sku).toBeDefined()
  const from = catalog.asOf
  const until = new Date(Date.parse(from) + 7 * 86_400_000).toISOString()
  let proposePosts = 0
  let approvePosts = 0
  page.on('request', req => {
    if (req.method() !== 'POST') return
    if (new URL(req.url()).pathname === api + '/propose') proposePosts++
    if (new URL(req.url()).pathname === api + '/approve') approvePosts++
  })
  await page.goto('/work/commercial-a')
  await signIn(page, sales)
  await page.getByLabel('Khách hàng', { exact: true }).selectOption(customerId)
  await page.getByLabel('Hiệu lực từ (UTC)', { exact: true }).fill(from)
  await page.getByLabel('Hiệu lực đến (UTC, không bao gồm)', { exact: true }).fill(until)
  await page.getByLabel('Chế độ thuế', { exact: true }).selectOption('EXCLUSIVE')
  await page.getByLabel('Chiết khấu cố định toàn đơn (VND)', { exact: true }).fill('101')
  await page.getByLabel('Số ngày thanh toán (0–365)', { exact: true }).fill('7')
  await page.getByLabel('Trần giá trị một đơn A (VND)', { exact: true }).fill('100000')
  await page.getByLabel('SKU 1', { exact: true }).selectOption(skuId)
  await page.getByLabel('Đơn giá VND 1', { exact: true }).fill('12345.6789')
  await page.getByLabel('Thuế suất 1', { exact: true }).fill('0.08')
  const confirmProposal = page.getByRole('checkbox', { name: 'Tôi xác nhận nội dung đề xuất.' })
  const propose = page.getByRole('button', { name: 'Lưu đề xuất', exact: true })
  await expect(confirmProposal).not.toBeChecked()
  await expect(propose).toBeDisabled()

  // These values used to pass the UI guard, fail JSON binding before a C1
  // receipt existed, and leave an uneditable pending request forever.
  const invalidCases = [
    { label: 'Hiệu lực từ (UTC)', value: 'not-a-dateZ', original: from },
    { label: 'Hiệu lực đến (UTC, không bao gồm)', value: '2026-02-30T00:00:00Z', original: until },
    { label: 'Số ngày thanh toán (0–365)', value: '9999999999', original: '7' },
    { label: 'Số ngày thanh toán (0–365)', value: '366', original: '7' },
  ]
  for (const invalid of invalidCases) {
    const field = page.getByLabel(invalid.label, { exact: true })
    await field.fill(invalid.value)
    await confirmProposal.check()
    await propose.click()
    await expect(field).toBeEnabled()
    await expect(page.getByText('Yêu cầu chưa xác định:', { exact: false })).toHaveCount(0)
    expect(proposePosts).toBe(0)
    await field.fill(invalid.original)
    await expect(confirmProposal).not.toBeChecked()
  }
  await confirmProposal.check()
  await context.setOffline(true)
  await expect(page.getByText('Ngoại tuyến — không đọc hoặc gửi cấu hình thương mại.')).toBeVisible()
  await expect(propose).toHaveCount(0)
  expect(proposePosts).toBe(0)
  await context.setOffline(false)
  await expect(propose).toBeEnabled()

  let proposalCommand: ProposalCommand | undefined
  let proposalId = ''
  await page.route(url => url.pathname === api + '/propose', async route => {
    proposalCommand = route.request().postDataJSON()
    const committed = await route.fetch({ maxRetries: 0 })
    expect(committed.status()).toBe(200)
    const result = await committed.json()
    expect(result).toMatchObject({ httpStatus: 200, code: 'APPLIED' })
    proposalId = result.id
    expect(proposalId).toBeTruthy()
    await route.abort()
  }, { times: 1 })
  await propose.click()
  await expect(page.getByText('Chưa rõ kết quả. Tra cứu hoặc gửi lại nguyên yêu cầu, không tạo mã mới.')).toBeVisible()
  await page.reload()
  const pending = page.getByText('Yêu cầu chưa xác định:', { exact: false })
  await expect(pending).toContainText(proposalCommand!.commandId)
  expect(proposePosts).toBe(1)
  await expect(propose).toBeDisabled()
  await page.route(url => url.pathname === api + '/commands/' + proposalCommand!.commandId, async route => {
    const committed = await route.fetch({ maxRetries: 0 })
    expect(committed.status()).toBe(200)
    await route.fulfill({ response: committed, status: 409 })
  }, { times: 1 })
  await page.getByRole('button', { name: 'Tra cứu kết quả', exact: true }).click()
  await expect(page.getByText('Chưa xác định được kết quả (APPLIED). Giữ nguyên yêu cầu gốc.')).toBeVisible()
  await expect(pending).toContainText(proposalCommand!.commandId)
  const replayResponse = page.waitForResponse(r => new URL(r.url()).pathname === api + '/propose' && r.request().method() === 'POST')
  await page.getByRole('button', { name: 'Gửi lại yêu cầu gốc', exact: true }).click()
  const replay = await replayResponse
  expect(replay.status()).toBe(200)
  expect(replay.request().postDataJSON()).toEqual(proposalCommand)
  expect(await replay.json()).toMatchObject({ code: 'APPLIED', id: proposalId, replayed: true })
  await expect(pending).toHaveCount(0)
  expect(proposePosts).toBe(2)

  const checkerCatalogResponse = await request.get(api, { headers: headers(checker) })
  expect(checkerCatalogResponse.status()).toBe(200)
  const proposed = (await checkerCatalogResponse.json() as Catalog).proposals.find(p => p.id === proposalId)!
  expect(proposed).toMatchObject({ planId: null, checker: null, input: {
    customerId, expectedVersion: 0, taxMode: 'EXCLUSIVE', orderDiscount: '101', termsDays: 7, creditCap: '100000',
    quotes: [{ skuId, unitPrice: '12345.6789', taxRate: '0.08' }],
  } })
  expect(Date.parse(proposed.input.effectiveFromUtc)).toBe(Date.parse(from))
  expect(Date.parse(proposed.input.effectiveUntilUtc)).toBe(Date.parse(until))
  await page.getByLabel('Chọn đề xuất để xem chi tiết').selectOption(proposalId)
  await expect(page.getByRole('button', { name: 'Phê duyệt chính sách', exact: true })).toHaveCount(0)

  const deniedApproval = { commandId: crypto.randomUUID(), proposalId, proposalHash: proposed.hash, confirmed: true }
  expect((await request.post(api + '/approve', { headers: headers(sales), data: deniedApproval })).status()).toBe(403)
  expect((await request.get(api, { headers: headers(warehouse) })).status()).toBe(403)
  expect((await request.post(api + '/propose', { headers: headers(checker),
    data: { ...proposalCommand, commandId: crypto.randomUUID() } })).status()).toBe(403)
  expect((await request.post(api + '/approve', { headers: headers(peer), data: deniedApproval })).status()).toBe(404)

  await page.goto('/work/orders')
  const draft = page.getByRole('form', { name: 'Tạo đơn A nháp' })
  await draft.getByRole('combobox', { name: 'Khách hàng', exact: true }).selectOption(customerId)
  await draft.getByRole('combobox', { name: 'ShipTo đã chọn', exact: true }).selectOption(shipToId)
  await draft.getByRole('combobox', { name: 'Chuyến', exact: true }).selectOption(tripId)
  await draft.getByRole('combobox', { name: 'SKU dòng 1', exact: true }).selectOption(skuId)
  await draft.getByLabel('Số lượng dòng 1', { exact: true }).fill('1')
  const draftResponse = page.waitForResponse(r => new URL(r.url()).pathname === c2 + '/drafts' && r.request().method() === 'POST')
  await draft.getByRole('button', { name: 'Lưu đơn nháp', exact: true }).click()
  const draftResult = await (await draftResponse).json()
  expect(draftResult.status).toBe('APPLIED')
  const orderId = draftResult.sourceId as string
  await page.goto('/work/orders?order=' + orderId)
  const order = page.locator('article[data-order-id="' + orderId + '"]')
  const beforeApproval = page.waitForResponse(r => new URL(r.url()).pathname === c2 + '/confirm' && r.request().method() === 'POST')
  await order.getByRole('button', { name: 'Confirm đơn', exact: true }).click()
  const deniedConfirm = await beforeApproval
  expect(deniedConfirm.status()).toBe(422)
  expect(await deniedConfirm.json()).toMatchObject({ status: 'REJECTED', reasonCode: 'F04_PRICE_PLAN_REQUIRED' })
  await expect(order).toContainText('Đơn nháp')

  await switchIdentity(page, warehouse)
  await expect(page.getByRole('navigation', { name: 'Công việc DEV' }).getByRole('link', { name: 'Giá và điều khoản A', exact: true })).toHaveCount(0)
  await switchIdentity(page, peer)
  const peerCatalogResponse = await request.get(api, { headers: headers(peer) })
  expect(peerCatalogResponse.status()).toBe(200)
  const peerCatalog = await peerCatalogResponse.json() as Catalog
  expect(peerCatalog.proposals.some(p => p.id === proposalId)).toBe(false)
  expect(peerCatalog.customers.some(c => c.id === customerId)).toBe(false)
  await expect(page.getByRole('option', { name: new RegExp(proposalId) })).toHaveCount(0)
  await expect(pending).toHaveCount(0)

  await switchIdentity(page, checker)
  await expect(page.getByRole('heading', { name: 'Lập đề xuất thương mại', exact: true })).toHaveCount(0)
  await page.getByLabel('Chọn đề xuất để xem chi tiết').selectOption(proposalId)
  const details = page.locator('section[aria-label="Giá và điều khoản A"]')
  await expect(details).toContainText(customer.code + ' — ' + customer.name)
  await expect(details).toContainText(sku.code + ' — ' + sku.name + ' / ' + sku.baseUom + ': 12345.6789 VND; thuế suất 0.08')
  await expect(details.locator('dt').filter({ hasText: /^Thuế$/ }).locator('+ dd')).toHaveText('EXCLUSIVE')
  await expect(details.locator('dt').filter({ hasText: /^Chiết khấu toàn đơn \(VND\)$/ }).locator('+ dd')).toHaveText('101')
  await expect(details.locator('dt').filter({ hasText: /^Điều khoản thanh toán$/ }).locator('+ dd')).toHaveText('7 ngày')
  await expect(details.locator('dt').filter({ hasText: /^Trần giá trị đơn A \(VND\)$/ }).locator('+ dd')).toHaveText('100000')
  await expect(details).toContainText(proposed.input.effectiveFromUtc + ' — ' + proposed.input.effectiveUntilUtc)
  await expect(details).toContainText(proposed.hash)
  await expect(details).toContainText(proposed.maker + ' / Chưa duyệt')
  const approve = page.getByRole('button', { name: 'Phê duyệt chính sách', exact: true })
  const confirmApproval = page.getByRole('checkbox', { name: 'Tôi đã đối chiếu toàn bộ đề xuất này.' })
  await expect(confirmApproval).not.toBeChecked()
  await expect(approve).toBeDisabled()
  await confirmApproval.check()
  let approvalCommand: ApprovalCommand | undefined
  let planId = ''
  await page.route(url => url.pathname === api + '/approve', async route => {
    approvalCommand = route.request().postDataJSON()
    expect(approvalCommand).toMatchObject({ proposalId, proposalHash: proposed.hash, confirmed: true })
    const committed = await route.fetch({ maxRetries: 0 })
    expect(committed.status()).toBe(200)
    const result = await committed.json()
    expect(result).toMatchObject({ httpStatus: 200, code: 'APPLIED' })
    planId = result.id
    expect(planId).toBeTruthy()
    await route.abort()
  }, { times: 1 })
  await approve.click()
  await expect(page.getByText('Chưa rõ kết quả. Tra cứu hoặc gửi lại nguyên yêu cầu, không tạo mã mới.')).toBeVisible()
  await page.reload()
  await expect(pending).toContainText(approvalCommand!.commandId)
  expect(approvePosts).toBe(1)
  await switchIdentity(page, sales)
  await expect(page.getByRole('heading', { name: 'Lập đề xuất thương mại', exact: true })).toBeVisible()
  await expect(pending).toHaveCount(0)
  await switchIdentity(page, checker)
  await expect(pending).toContainText(approvalCommand!.commandId)
  await context.setOffline(true)
  await expect(page.getByRole('button', { name: 'Tra cứu kết quả', exact: true })).toBeDisabled()
  await expect(page.getByRole('button', { name: 'Gửi lại yêu cầu gốc', exact: true })).toBeDisabled()
  expect(approvePosts).toBe(1)
  await context.setOffline(false)
  const recoveredResponse = page.waitForResponse(r => new URL(r.url()).pathname === api + '/commands/' + approvalCommand!.commandId)
  await page.getByRole('button', { name: 'Tra cứu kết quả', exact: true }).click()
  const recovered = await recoveredResponse
  expect(recovered.status()).toBe(200)
  expect(await recovered.json()).toMatchObject({ httpStatus: 200, code: 'APPLIED', id: planId, replayed: true })
  await expect(pending).toHaveCount(0)
  await page.getByLabel('Chọn đề xuất để xem chi tiết').selectOption(proposalId)
  await expect(details).toContainText(planId)
  await expect(details).toContainText('Đang hiệu lực')
  await expect(approve).toHaveCount(0)
  expect(approvePosts).toBe(1)

  await switchIdentity(page, sales)
  await page.goto('/work/orders?order=' + orderId)
  const confirmedResponse = page.waitForResponse(r => new URL(r.url()).pathname === c2 + '/confirm' && r.request().method() === 'POST')
  await order.getByRole('button', { name: 'Confirm đơn', exact: true }).click()
  const confirmed = await confirmedResponse
  expect(confirmed.status()).toBe(200)
  const confirmedResult = await confirmed.json()
  expect(confirmedResult.status).toBe('APPLIED')
  const confirmSourceId = confirmedResult.sourceId as string
  expect(confirmSourceId).toBeTruthy()
  await expect(order).toContainText('Đã Confirm · Chưa giữ hàng')
  await expect(order).toContainText('12.345,6789 VND')
  await expect(order).toContainText('Hạn 7 ngày')
  await expect(order).toContainText(confirmSourceId)

  await writeFile(join(folder, 'commercial-browser.json'), JSON.stringify({ customerId, skuId, shipToId, tripId,
    proposalCommand, proposalId, proposalHash: proposed.hash, approvalCommand, planId, orderId, confirmSourceId,
    proposePosts, approvePosts, invalidInputsBlocked: true, invalidCases: invalidCases.map(({ label, value }) => ({ label, value })),
    offlineBlocked: true, inconsistentLookupRetainedPending: true, pendingIsolatedByActor: true,
    preApprovalConfirmDenied: true, peerIsolated: true,
    roleDenials: { salesApprove: 403, warehouseRead: 403, checkerPropose: 403, peerApprove: 404 },
  }, null, 2))
})
