import { expect, test } from '@playwright/test'
import { readFile, writeFile } from 'node:fs/promises'
import { join } from 'node:path'

const api = '/api/synthetic/app03/b-lot-warehouse'
type Command = { kind: string; commandId: string; sourceId: string | null; requestJson: string }
type Receipt = { runId: string; phase: string; tenant: string; trip: string; warehouse: string; sku: string;
  rightId: string; commands: Command[]; posts: number; lookups: number[] }

test('ordinary workspace warehouse qualification and fresh-browser original recovery', async ({ page, request }) => {
  const { APP02C1_RUN_ID: runId, B01W_PHASE: phase, B01W_DIR: directory, B01W_TENANT: tenant,
    B01W_TOKEN: token, B01W_TRIP: trip, B01W_WH: warehouse, B01W_SKU: sku } = process.env
  if (!runId || !phase || !directory || !tenant || !token || !trip || !warehouse || !sku) throw new Error('Missing owned inputs')
  const headers = { Authorization: 'Bearer ' + token }
  const receipt: Receipt = { runId, phase, tenant, trip, warehouse, sku, rightId: '', commands: [], posts: 0, lookups: [] }
  page.on('request', req => { if (req.method() === 'POST' && new URL(req.url()).pathname.startsWith(api + '/')) receipt.posts++ })
  await page.goto('/')
  await page.getByLabel('Mã truy cập DEV').evaluate((input: HTMLInputElement, value) => { input.value = value }, token)
  await page.getByRole('button', { name: 'Kết nối', exact: true }).click()
  await expect(page.getByRole('navigation', { name: 'Công việc DEV' })).toBeVisible()
  await page.goto('/work/b-lot-warehouse')
  await expect(page.getByRole('heading', { name: 'Kho B theo lô — kiểm chứng DEV' })).toBeVisible()
  const tripInput = page.getByLabel('Chuyến kho B theo lô')
  await expect(tripInput).toBeEnabled()
  await tripInput.selectOption(trip)
  const pair = page.getByLabel('Cặp kho và SKU đã chuẩn bị')
  const right = page.getByLabel('Quota B để mở xe hoặc nạp')
  async function submit(kind: string, label: string, code: string) {
    const [response] = await Promise.all([
      page.waitForResponse(r => r.request().method() === 'POST' && new URL(r.url()).pathname === api + '/' + kind),
      page.getByRole('button', { name: label, exact: true }).click(),
    ])
    expect(response.status()).toBe(200)
    const outcome = await response.json()
    expect(outcome).toMatchObject({ status: 'APPLIED', outcomeCode: code, replayed: false })
    const body = response.request().postDataJSON()
    expect(body.tripId).toBe(trip)
    receipt.commands.push({ kind, commandId: body.commandId, sourceId: outcome.sourceId ?? null, requestJson: JSON.stringify(body) })
    await expect(page.getByRole('status').filter({ hasText: label + ' thành công.' })).toBeVisible()
  }
  async function scopedRight() {
    const response = await request.get(api + '/trips/' + trip + '/rights', { headers })
    expect(response.status()).toBe(200)
    const rights = (await response.json() as { right: { id: string; skuId: string; warehouseId: string; granted: string; loaded: string; warehouseHeld: string }; opening: string }[])
      .filter(x => x.right.skuId === sku && x.right.warehouseId === warehouse)
    expect(rights).toHaveLength(1)
    return rights[0]
  }
  if (phase === 'load') {
    await expect(pair).toBeEnabled()
    await pair.selectOption(warehouse + ':' + sku)
    await page.getByRole('button', { name: 'Kiểm tra tồn khả dụng theo lô', exact: true }).click()
    await page.getByLabel('Số lượng cấp quota theo lô').fill('5')
    await submit('quota', 'Cấp quota theo lô', 'B_QUOTA_GRANTED')
    const held = await scopedRight()
    expect(held.opening).toBe('MISSING')
    expect(Number(held.right.granted)).toBe(5)
    expect(Number(held.right.warehouseHeld)).toBe(5)
    receipt.rightId = held.right.id
    await right.selectOption(receipt.rightId)
    const confirmation = page.getByLabel('Xác nhận xe thực sự trống cho SKU (0 EA / 0 VND)')
    await expect(confirmation).not.toBeChecked()
    await expect(page.getByRole('button', { name: 'Mở xe 0/0', exact: true })).toBeDisabled()
    await confirmation.check()
    await submit('open', 'Mở xe 0/0', 'B_VEHICLE_OPENED')
    // Changing the stock pair must invalidate the previously selected right.
    await pair.selectOption('')
    await expect(right).toHaveValue('')
    await expect(page.getByRole('button', { name: 'Nạp hàng theo lô', exact: true })).toBeDisabled()
    await pair.selectOption(warehouse + ':' + sku)
    await right.selectOption(receipt.rightId)
    await expect(page.getByLabel('Số lượng nạp B theo lô')).toBeEnabled()
    await page.getByLabel('Số lượng nạp B theo lô').fill('4')
    await submit('load', 'Nạp hàng theo lô', 'MANIFEST_LOADED')
  } else {
    const original = JSON.parse(await readFile(join(directory, 'load-' + tenant + '.json'), 'utf8')) as Receipt
    expect(original).toMatchObject({ runId, tenant, trip, warehouse, sku, posts: 3 })
    receipt.rightId = original.rightId
    receipt.commands = original.commands
    for (const command of original.commands) {
      const lookup = await request.get(api + '/trips/' + trip + '/' + (command.kind === 'quota' ? 'grants' : 'commands') + '/' + command.commandId, { headers })
      expect(lookup.status()).toBe(200)
      receipt.lookups.push(lookup.status())
      expect(await lookup.json()).toMatchObject({ status: 'APPLIED', replayed: true, sourceId: command.sourceId })
    }
  }
  const loaded = await scopedRight()
  expect(loaded.opening).toBe('PRESENT')
  expect(loaded.right.id).toBe(receipt.rightId)
  expect(Number(loaded.right.granted)).toBe(5)
  expect(Number(loaded.right.loaded)).toBe(4)
  expect(Number(loaded.right.warehouseHeld)).toBe(1)
  await expect(page.getByRole('table', { name: 'Quota B theo lô' }).getByRole('row').filter({ hasText: /B01W-SKU-/ })).toHaveCount(1)
  expect(receipt.posts).toBe(phase === 'load' ? 3 : 0)
  await writeFile(join(directory, phase + '-' + tenant + '.json'), JSON.stringify(receipt, null, 2))
})
