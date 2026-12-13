import { writeFile } from 'node:fs/promises'
import { join } from 'node:path'
import { expect, test } from '@playwright/test'
import { open } from '../e2e-app03-7/return-refund'
import { accounting } from '../e2e-app05-2/fixture'

test('post the original exact-cash B delivery in the existing W3D host', async ({ context }) => {
  const runId = process.env.APP02C1_RUN_ID!
  const trip = process.env.B01W3D_TRIP!
  const delivery = process.env.B01W3D_DELIVERY!
  const sourceLine = process.env.B01W3D_SOURCE_LINE!
  const directory = process.env.B01W3D_FINANCE_DIR!
  for (const id of [trip, delivery, sourceLine])
    expect(id).toMatch(/^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i)
  const page = await open(context, 'ACCOUNTANT', 'finance?delivery=' + delivery + '&source=' + sourceLine)
  await expect(page.locator('li[data-delivery="' + delivery + '"]').getByRole('button')).toHaveAttribute('aria-pressed', 'true')
  const calls: unknown[] = []
  for (const [operation, label, status] of [
    ['receive', 'Tiếp nhận nguồn', 'RECEIVED'], ['post', 'Ghi sổ nguồn', 'POSTED'],
  ]) {
    const path = accounting + '/' + delivery + '/' + operation
    const [response] = await Promise.all([
      page.waitForResponse(r => r.url().endsWith(path) && r.request().method() === 'POST', { timeout: 20_000 }),
      page.getByRole('button', { name: label, exact: true }).click(),
    ])
    const body = await response.json()
    expect(response.status(), path).toBe(200)
    expect(body).toMatchObject({ sourceLineId: sourceLine, status, id: expect.any(String) })
    calls.push({ operation, httpStatus: response.status(), request: response.request().postDataJSON(), response: body })
    // Keep the browser response/request evidence even if the next action fails.
    await writeFile(join(directory, 'browser.json'), JSON.stringify({
      runId, tenant: 'tenant-a', trip, delivery, sourceLine, calls, status: 'INCOMPLETE',
    }, null, 2))
  }
  await writeFile(join(directory, 'browser.json'), JSON.stringify({
    runId, tenant: 'tenant-a', trip, delivery, sourceLine, calls, status: 'PASS',
  }, null, 2))
})
