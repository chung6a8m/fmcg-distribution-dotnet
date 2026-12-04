import { expect, test, type Page } from '@playwright/test'
import { readFile, writeFile, rename } from 'node:fs/promises'
import { join } from 'node:path'
import { createHash } from 'node:crypto'

const app03 = '/api/synthetic/app03'
const c1 = '/api/synthetic/app02c1'
const gr = app03 + '/goods-receipts'
const commercial = app03 + '/commercial-b'
const guid = /^[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12}$/i
type Write = { name: string; path: string; commandId: string; id: string;
  input: Record<string, unknown>; outcome: Record<string, unknown> }
type Stage = { runId: string; phase: string; tenant: string; businessDate: string; writes: Write[]; posts: string[];
  reads: { name: string; status: number; data: unknown }[]; completed: boolean }
const { APP02C1_RUN_ID: run, B01E3_OWNER_PHASE: phase, B01E3_OWNER_DATE: date,
  B01E3_OWNER_DIR: directory, B01E3_OWNER_A: salesA, B01E3_OWNER_B: salesB,
  B01E3_OWNER_CHECKER_A: checkerA, B01E3_OWNER_CHECKER_B: checkerB } = process.env

async function signIn(page: Page, token: string, tenant: string, actor: string) {
  await page.goto('/')
  await page.getByLabel('Mã truy cập DEV').evaluate((input: HTMLInputElement, value) => { input.value = value }, token)
  await page.getByRole('button', { name: 'Kết nối', exact: true }).click()
  await expect(page.getByRole('navigation', { name: 'Công việc DEV' })).toBeVisible()
  await expect(page.getByText(tenant + ' · ' + actor, { exact: true })).toBeVisible()
  await expect(page.locator('time')).toHaveAttribute('datetime', date!)
}

for (const tenant of ['tenant-a', 'tenant-b'] as const) {
  test(tenant + ': self-created lot preparation and durable independent B quote', async ({ page, browser, request, baseURL }) => {
    if (!run || !directory || !phase || !date || !salesA || !salesB || !checkerA || !checkerB)
      throw new Error('Missing owned launcher inputs')
    const sales = tenant === 'tenant-a' ? salesA : salesB
    const checker = tenant === 'tenant-a' ? checkerA : checkerB
    const peer = tenant === 'tenant-a' ? 'tenant-b' : 'tenant-a'
    const suffix = tenant.slice(-1).toUpperCase()
    const skuCode = 'SKU-OWNER-B-' + suffix
    const warehouseCode = 'WH-OWNER-B-' + suffix
    const customerCode = 'C-OWNER-B-' + suffix
    const stage: Stage = { runId: run, phase, tenant, businessDate: date, writes: [], posts: [], reads: [], completed: false }
    const file = join(directory, phase + '-' + tenant + '.json')
    const publish = async () => {
      await writeFile(file + '.pending', JSON.stringify(stage, null, 2))
      await rename(file + '.pending', file)
    }
    const observe = (p: Page) => p.on('request', req => {
      const path = new URL(req.url()).pathname
      if (req.method() === 'POST' && path.startsWith('/api/')) stage.posts.push(path)
    })
    observe(page)
    async function submit(p: Page, name: string, path: string, button: string, scope = p.getByRole('button', { name: button, exact: true })) {
      const [response] = await Promise.all([
        p.waitForResponse(r => new URL(r.url()).pathname === path && r.request().method() === 'POST'),
        scope.click(),
      ])
      expect(response.status()).toBe(200)
      const input = response.request().postDataJSON() as Record<string, unknown>
      const outcome = await response.json() as Record<string, unknown>
      expect(input.commandId).toMatch(guid)
      expect(outcome.id).toMatch(guid)
      expect(outcome).toMatchObject({ code: 'APPLIED', replayed: false })
      const row = { name, path, commandId: String(input.commandId), id: String(outcome.id), input, outcome }
      stage.writes.push(row)
      await publish()
      return row
    }
    async function read(name: string, path: string, token = sales, status = 200) {
      const response = await request.get(path, { headers: { Authorization: 'Bearer ' + token } })
      const data = response.status() === 200 ? await response.json() : null
      stage.reads.push({ name, status: response.status(), data })
      await publish()
      expect(response.status()).toBe(status)
      return data
    }
    async function original(p: string, t: 'tenant-a' | 'tenant-b' = tenant) {
      const value = JSON.parse(await readFile(join(directory!, p + '-' + t + '.json'), 'utf8')) as Stage
      expect(value).toMatchObject({ runId: run, phase: p, tenant: t, completed: true })
      return value
    }
    function write(rows: Write[], name: string) {
      const matches = rows.filter(row => row.name === name)
      expect(matches).toHaveLength(1)
      return matches[0]
    }
    let checkerPage: Page | undefined
    try {
      await publish()
      await signIn(page, sales, tenant, 'c1-dev-sales')
      let writes: Write[]
      if (phase === 'start') {
        await page.goto('/work/skus')
        await page.getByLabel('Mã hàng', { exact: true }).fill(skuCode)
        await page.getByLabel('Tên hàng').fill('Hàng kiểm chứng Owner ' + suffix)
        await page.getByLabel('Đơn vị tính cơ sở').fill('EA')
        const sku = await submit(page, 'sku', app03 + '/skus/create', 'Lưu hàng hóa')
        await expect(page.getByRole('table', { name: 'Danh sách hàng hóa' }).getByRole('row').filter({ hasText: skuCode })).toHaveCount(1)

        await page.goto('/work/warehouses')
        await page.getByLabel('Mã kho', { exact: true }).fill(warehouseCode)
        const wh = await submit(page, 'warehouse', app03 + '/warehouses/save', 'Lưu kho')
        await expect(page.getByRole('table', { name: 'Danh sách kho' }).getByRole('row').filter({ hasText: warehouseCode })).toHaveCount(1)

        await page.goto('/work/customers')
        await page.getByRole('button', { name: 'Thêm khách hàng', exact: true }).click()
        await page.getByLabel('Mã khách hàng').fill(customerCode)
        await page.getByLabel('Tên khách hàng').fill('Khách kiểm chứng Owner ' + suffix)
        const customer = await submit(page, 'customer', c1 + '/customers/save', 'Lưu')
        await expect(page.getByRole('heading', { name: 'Khách kiểm chứng Owner ' + suffix, exact: true })).toBeVisible()
        await page.getByRole('button', { name: 'Nhập địa chỉ một lần' }).click()
        await page.getByLabel('Quốc gia').selectOption('VN')
        await page.getByLabel('Vùng DEV').selectOption('HCM')
        await page.getByLabel('Khu vực').fill('Khu DEV')
        await page.getByLabel('Địa chỉ giao', { exact: true }).fill('25 Duong ' + customerCode)
        await page.getByLabel('Người nhận').fill('Nguoi Nhan')
        const selection = await submit(page, 'selection', c1 + '/ship-to-selections', 'Lưu lựa chọn')
        expect(selection.input.customerId).toBe(customer.id)

        await page.goto('/work/goods-receipts')
        await page.getByLabel('Kho tự tạo').selectOption(wh.id)
        await page.getByLabel('SKU tự tạo').selectOption(sku.id)
        await page.getByLabel('Bước số lượng cơ sở').fill('1')
        const empty = page.getByRole('checkbox', { name: 'Xác nhận cặp kho/SKU thực sự trống, tồn đầu 0/0' })
        await expect(empty).not.toBeChecked()
        await empty.check()
        const ready = await submit(page, 'readiness', gr + '/readiness', 'Chuẩn bị nhận hàng')
        await expect(page.getByText('Đã chuẩn bị tồn đầu 0/0.', { exact: false })).toBeVisible()

        for (const [name, quantity, expiry] of [['EARLY', '4', '2026-11-28'], ['LATE', '6', '2026-11-30']]) {
          await page.getByLabel('Mã chứng từ nguồn').fill('GR-OWNER-' + suffix + '-' + name)
          await page.getByLabel('Kho nhận').selectOption(wh.id)
          await page.getByLabel('SKU dòng 1').selectOption(sku.id)
          await page.getByLabel('Số lượng dòng 1').fill(quantity)
          await page.getByLabel('Lô dòng 1').fill('OWNER-' + suffix + '-' + name)
          await page.getByLabel('Hạn dùng dòng 1').fill(expiry)
          await page.getByLabel('Đơn giá vốn dòng 1').fill('12000')
          const counted = page.getByRole('checkbox', { name: 'Đã kiểm đếm và thực nhận' })
          await expect(counted).not.toBeChecked()
          await counted.check()
          await submit(page, name.toLowerCase(), gr + '/post', 'Ghi phiếu nhập')
          await expect(page.getByText('Đã ghi phiếu nhập hàng vào cơ sở dữ liệu.')).toBeVisible()
        }
        await page.getByRole('button', { name: 'Kiểm tra chuẩn bị bán A', exact: true }).click()
        const pair = page.getByRole('table', { name: 'Điều kiện chuẩn bị bán A' }).getByRole('row').filter({ hasText: skuCode }).filter({ hasText: warehouseCode })
        await expect(pair).toContainText('Đạt kiểm tra trước / Chưa mở bán')
        await pair.getByRole('button', { name: 'Chọn chuẩn bị' }).click()
        const promote = page.getByRole('region', { name: 'Xác nhận chuẩn bị tồn A' })
        const confirm = promote.getByRole('checkbox')
        await expect(confirm).not.toBeChecked()
        await confirm.check()
        const promoted = await submit(page, 'promotion', gr + '/sales-readiness', 'Chuẩn bị tồn A', promote.getByRole('button', { name: 'Chuẩn bị tồn A' }))
        expect(promoted.input).toMatchObject({ readinessId: ready.id, skuId: sku.id, warehouseId: wh.id })
        await expect(page.getByText('Đã chuẩn bị tồn cho A;', { exact: false })).toBeVisible()

        const catalog = await read('maker-catalog', commercial)
        expect(catalog.customers.find((c: { id: string }) => c.id === customer.id)?.version).toBe(0)
        expect(catalog.skus.some((s: { id: string }) => s.id === sku.id)).toBe(true)
        // The launcher clock is fixed at 02:00 UTC on the business date.
        // Preserve the exact UTC instant without local-time conversion.
        const raw = String(catalog.asOf)
        const from = raw.endsWith('Z') ? raw : raw.endsWith('+00:00') ? raw.slice(0, -6) + 'Z' : raw + 'Z'
        expect(from).toMatch(/^2026-11-23T02:00:00(?:\.0{1,7})?Z$/)
        await page.goto('/work/commercial-b')
        await page.getByLabel('Khách hàng', { exact: true }).selectOption(customer.id)
        await page.getByLabel('Hiệu lực từ (UTC)', { exact: true }).fill(from)
        await page.getByLabel('Hiệu lực đến (UTC, không bao gồm)', { exact: true }).fill('2026-11-30T02:00:00Z')
        await page.getByLabel('Chế độ thuế', { exact: true }).selectOption('EXCLUSIVE')
        await page.getByLabel('Chiết khấu cố định toàn đơn (VND)', { exact: true }).fill('0')
        await page.getByLabel('Số ngày thanh toán B (phải 0)', { exact: true }).fill('0')
        await page.getByLabel('Tín dụng B (VND, phải 0)', { exact: true }).fill('0')
        await page.getByLabel('SKU 1', { exact: true }).selectOption(sku.id)
        await page.getByLabel('Đơn giá VND 1', { exact: true }).fill('20000')
        await page.getByLabel('Thuế suất 1', { exact: true }).fill('0')
        const proposalConfirm = page.getByRole('checkbox', { name: 'Tôi xác nhận nội dung đề xuất.' })
        await expect(proposalConfirm).not.toBeChecked()
        await proposalConfirm.check()
        await submit(page, 'proposal', commercial + '/propose', 'Lưu đề xuất')
        writes = [...stage.writes]
      } else {
        writes = [...(await original('start')).writes]
        if (phase === 'next-day') writes.push(...(await original('resume')).writes)
      }

      const sku = write(writes, 'sku'), wh = write(writes, 'warehouse'), customer = write(writes, 'customer')
      const selection = write(writes, 'selection'), ready = write(writes, 'readiness'), promoted = write(writes, 'promotion')
      const proposal = write(writes, 'proposal')
      for (const [name, path] of [
        ['sku', app03 + '/skus/commands/'], ['warehouse', app03 + '/warehouses/commands/'],
        ['customer', c1 + '/commands/'], ['selection', c1 + '/commands/'],
        ['proposal', commercial + '/commands/'],
      ]) {
        const row = write(writes, name)
        expect(await read('lookup-' + name, path + row.commandId)).toMatchObject({ id: row.id, code: 'APPLIED', replayed: true })
      }
      const detail = await read('customer-detail', c1 + '/customers/' + customer.id)
      expect(detail.customer).toMatchObject({ id: customer.id, code: customerCode })
      expect(detail.selections.filter((s: { id: string }) => s.id === selection.id)).toHaveLength(1)
      const stock = await read('sales-readiness', gr + '/sales-readiness')
      const pair = stock.pairs.find((p: { readinessId: string }) => p.readinessId === ready.id)
      expect(pair).toMatchObject({ skuId: sku.id, warehouseId: wh.id, transitionId: promoted.id, status: 'A_STOCK_READY', receiptLines: 2 })
      expect(Number(pair.quantity)).toBe(10)
      expect(Number(pair.value)).toBe(120000)
      for (const name of ['early', 'late']) {
        const row = write(writes, name)
        const input = row.input as { commandId: string; warehouseId: string; sourceNumber: string; note: string | null;
          confirmed: boolean; lines: { skuId: string; quantity: string; lotCode: string; expiry: string; unitCost: string }[] }
        const fields = ['APP03-GR-v1', tenant, 'c1-dev-sales', input.commandId, input.warehouseId,
          input.sourceNumber, input.note, input.confirmed ? '1' : '0', String(input.lines.length),
          ...input.lines.flatMap(l => [l.skuId, l.quantity, l.lotCode, l.expiry, l.unitCost])]
        const hash = createHash('sha256').update(fields.map(v => v === null ? '-' : Buffer.from(v, 'utf8').toString('base64')).join('\n')).digest('hex')
        expect(await read('lookup-' + name, gr + '/commands/' + row.commandId + '?hash=' + hash))
          .toMatchObject({ id: row.id, code: 'APPLIED', replayed: true })
        const receipt = await read('receipt-' + name, gr + '/' + row.id)
        expect(receipt.header.id).toBe(row.id)
        expect(receipt.lines).toHaveLength(1)
        expect(receipt.lines[0].skuId).toBe(sku.id)
      }

      // The pending proposal is deliberately not approved on Start. A real
      // Stop/Resume with fresh signed credentials is required before approval.
      const before = await read('checker-catalog-before', commercial, checker)
      const pending = before.proposals.find((p: { id: string }) => p.id === proposal.id)
      expect(pending).toMatchObject({ maker: 'c1-dev-sales',
        planId: phase === 'next-day' ? write(writes, 'approval').id : null })
      if (phase === 'resume') {
        const context = await browser.newContext({ baseURL, serviceWorkers: 'block' })
        try {
          checkerPage = await context.newPage()
          observe(checkerPage)
          await signIn(checkerPage, checker, tenant, 'app03-commercial-checker')
          await checkerPage.goto('/work/commercial-b')
          await checkerPage.getByLabel('Chọn đề xuất để xem chi tiết').selectOption(proposal.id)
          const confirm = checkerPage.getByRole('checkbox', { name: 'Tôi đã đối chiếu toàn bộ đề xuất này.' })
          await expect(confirm).not.toBeChecked()
          await confirm.check()
          const approval = await submit(checkerPage, 'approval', commercial + '/approve', 'Phê duyệt chính sách')
          expect(approval.input).toMatchObject({ proposalId: proposal.id, proposalHash: pending.hash, confirmed: true })
          writes.push(approval)
        } finally { await context.close() }
      }
      if (phase !== 'start') {
        const approval = write(writes, 'approval')
        expect(await read('lookup-approval', commercial + '/commands/' + approval.commandId, checker))
          .toMatchObject({ id: approval.id, code: 'APPLIED', replayed: true })
        const after = await read('checker-catalog-after', commercial, checker)
        expect(after.proposals.find((p: { id: string }) => p.id === proposal.id))
          .toMatchObject({ id: proposal.id, planId: approval.id, checker: 'app03-commercial-checker' })
        const peerStart = (await original('start', peer)).writes
        const peerSku = write(peerStart, 'sku')
        const peerProposal = write(peerStart, 'proposal')
        await read('peer-sku-lookup', app03 + '/skus/commands/' + peerSku.commandId, sales, 404)
        await read('peer-proposal-lookup', commercial + '/commands/' + peerProposal.commandId, sales, 404)
        await read('peer-receipt', gr + '/' + write(peerStart, 'early').id, sales, 404)
      }
      expect(stage.posts).toEqual(stage.writes.map(w => w.path))
      stage.completed = true
    } finally {
      await publish()
    }
  })
}
