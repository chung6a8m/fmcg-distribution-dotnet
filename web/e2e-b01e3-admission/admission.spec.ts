import { expect, test } from '@playwright/test'
import { readFile, writeFile } from 'node:fs/promises'
import { join } from 'node:path'

const d2 = '/api/synthetic/app02d2'
const warehouses = '/api/synthetic/app03/warehouses'
const { APP02C1_RUN_ID: run, B01E3_PHASE: phase, B01E3_BUSINESS_DATE: businessDate,
  B01E3_EVIDENCE_DIR: directory, B01E3_TOKEN_A: tokenA, B01E3_TOKEN_B: tokenB } = process.env
const auth = (token: string) => ({ Authorization: 'Bearer ' + token })
type Original = { commandId: string; warehouseId: string; code: string }
const guid = /^[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}$/i

for (const tenant of ['tenant-a', 'tenant-b'] as const) {
  test(tenant + ': normal B sale containment and persistent original warehouse result', async ({ page, request }) => {
    if (!run || !directory || !phase || !businessDate || !tokenA || !tokenB) throw new Error('Missing owned session evidence inputs')
    const token = tenant === 'tenant-a' ? tokenA : tokenB
    const peer = tenant === 'tenant-a' ? 'tenant-b' : 'tenant-a'
    const code = tenant === 'tenant-a' ? 'WH-B01E3-A' : 'WH-B01E3-B'
    const peerCode = tenant === 'tenant-a' ? 'WH-B01E3-B' : 'WH-B01E3-A'
    await page.goto('/')
    await page.getByLabel('Mã truy cập DEV').evaluate((input: HTMLInputElement, value) => { input.value = value }, token)
    await page.getByRole('button', { name: 'Kết nối', exact: true }).click()
    await expect(page.getByText(tenant + ' · c1-dev-sales')).toBeVisible()
    await expect(page.locator('time')).toHaveAttribute('datetime', businessDate)
    const tripsResponse = await request.get(d2 + '/trips', { headers: auth(token) })
    expect(tripsResponse.status()).toBe(200)
    const trips = await tripsResponse.json() as { tripId: string; canSell?: boolean }[]
    const trip = trips.find(t => t.canSell === true)
    expect(trip?.tripId).toMatch(guid)
    const catalogResponse = await request.get(d2 + '/trips/' + trip!.tripId, { headers: auth(token) })
    expect(catalogResponse.status()).toBe(200)
    const catalog = await catalogResponse.json() as { tripId: string; lotSaleVerifier?: boolean; lines: { lotTracked?: boolean }[] }
    expect(catalog.tripId).toBe(trip!.tripId)
    expect(catalog.lotSaleVerifier ?? false).toBe(false)
    const lotLines = catalog.lines.filter(row => row.lotTracked === true).length
    expect(lotLines).toBe(0)
    const preview = await request.post(d2 + '/b01d/preview', { data: {}, headers: auth(token) })
    const sale = await request.post(d2 + '/b01d/sales', { data: {}, headers: auth(token) })
    expect(preview.status()).toBe(404)
    expect(sale.status()).toBe(404)
    await page.goto('/work/b-sale?trip=' + trip!.tripId)
    await expect(page.getByLabel('Chuyến', { exact: true })).toHaveValue(trip!.tripId)
    await expect(page.getByText(/EA nguyên, hàng không quản lý lô/)).toBeVisible()
    await expect(page.getByRole('option').filter({ hasText: 'Lô / FEFO' })).toHaveCount(0)
    await expect(page.getByText(/Verifier B01D/)).toHaveCount(0)

    await page.getByRole('navigation', { name: 'Công việc DEV' })
      .getByRole('link', { name: 'Danh mục kho', exact: true }).click()
    const table = page.getByRole('table', { name: 'Danh sách kho' })
    await expect(table).toBeVisible()
    await expect(table.getByRole('row').filter({ hasText: peerCode })).toHaveCount(0)
    let originalPosts = 0
    let lookupStatus: number | null = null
    let peerLookupStatus: number | null = null
    let original: Original
    if (phase === 'start') {
      await expect(table.getByRole('row').filter({ hasText: code })).toHaveCount(0)
      let committed: Original | undefined
      await page.route('**' + warehouses + '/save', async route => {
        originalPosts++
        const command = route.request().postDataJSON() as { commandId: string; code: string }
        expect(command.commandId).toMatch(guid)
        expect(command.code).toBe(code)
        const response = await route.fetch({ maxRetries: 0 })
        expect(response.status()).toBe(200)
        const result = await response.json() as { id: string; code: string; replayed: boolean }
        expect(result).toMatchObject({ code: 'APPLIED', replayed: false })
        expect(result.id).toMatch(guid)
        committed = { commandId: command.commandId, warehouseId: result.id, code }
        await route.abort()
      }, { times: 1 })
      await page.getByLabel('Mã kho', { exact: true }).fill(code)
      await page.getByRole('button', { name: 'Lưu kho', exact: true }).click()
      await expect(page.getByText('Chưa rõ kết quả lưu kho. Tra cứu hoặc gửi lại đúng yêu cầu gốc.')).toBeVisible()
      expect(originalPosts).toBe(1)
      if (!committed) throw new Error('Missing committed browser outcome')
      original = committed
      await page.reload()
      await expect(page.getByRole('region', { name: 'Khôi phục yêu cầu' })).toContainText(original.commandId)
      // Leave the original result unresolved in this tab. Next phase opens a fresh
      // browser and independently looks up the durable server outcome, not a retry.
    } else {
      original = JSON.parse(await readFile(join(directory, 'start-' + tenant + '.json'), 'utf8')) as Original
      const peerOriginal = JSON.parse(await readFile(join(directory, 'start-' + peer + '.json'), 'utf8')) as Original
      expect(original.code).toBe(code)
      const lookup = await request.get(warehouses + '/commands/' + original.commandId, { headers: auth(token) })
      lookupStatus = lookup.status()
      expect(lookupStatus).toBe(200)
      expect(await lookup.json()).toMatchObject({ id: original.warehouseId, code: 'APPLIED', replayed: true })
      const denied = await request.get(warehouses + '/commands/' + peerOriginal.commandId, { headers: auth(token) })
      peerLookupStatus = denied.status()
      expect(peerLookupStatus).toBe(404)
      await expect(table.getByRole('row').filter({ hasText: code })).toContainText('Chưa kích hoạt')
      await expect(table.getByRole('row').filter({ hasText: code })).toHaveCount(1)
      await expect(table.getByRole('row').filter({ hasText: peerCode })).toHaveCount(0)
    }
    await writeFile(join(directory, phase + '-' + tenant + '.json'), JSON.stringify({
      ...original, runId: run, phase, tenant, businessDate, originalPosts, lookupStatus, peerLookupStatus,
      tripId: trip!.tripId, lotSaleVerifier: catalog.lotSaleVerifier ?? false, lotLines,
      previewStatus: preview.status(), saleStatus: sale.status(),
    }, null, 2))
  })
}
