import { expect, test } from '@playwright/test'
import { attachC4ConnectWitness, markC4Connect, observeC4Assertion } from '../e2e-app02c4/connect-witness'

const origin = 'http://127.0.0.1:49171'
type Evidence = Record<string, any>

test('pending at failed assertion is distinct from abort after teardown boundary', async ({ page }) => {
  const events: Evidence[] = [], milestones: Evidence[] = []
  await attachC4ConnectWitness(page, row => events.push(row), row => milestones.push(row))
  let release!: () => void
  const blocked = new Promise<void>(resolve => { release = resolve })
  await page.route(origin + '/sales/delivery', route => route.fulfill({ contentType: 'text/html', body: '<main></main>' }))
  await page.route(origin + '/api/synthetic/app02c2/session', async route => {
    await blocked
    await route.abort('failed')
  })
  await page.goto(origin + '/sales/delivery')
  markC4Connect(page, 'connect-start')
  await page.evaluate(() => { void fetch('/api/synthetic/app02c2/session').then(r => r.json()).catch(() => {}) })
  try {
    await expect.poll(() => events.some(r => r.phase === 'network-start')).toBe(true)
    let original: unknown
    let observed: unknown
    try {
      await observeC4Assertion(page, 'initial-ar', async () => {
        try { await expect(page.getByText('ready')).toBeVisible({ timeout: 100 }) }
        catch (error) { original = error; throw error }
      })
    } catch (error) { observed = error }
    expect(original).toBeInstanceOf(Error)
    expect(observed).toBe(original)
    const failure = milestones.find(r => r.phase === 'assertion-fail')!
    expect(failure.requests).toHaveLength(1)
    expect(failure.requests[0].phases).not.toContain('fetch-rejected')
    expect(failure.requests[0].phases).not.toContain('parse-complete')
    markC4Connect(page, 'teardown-start')
    release()
    await expect.poll(() => events.some(r => r.phase === 'network-failed' && r.duringTeardown === true)).toBe(true)
    await expect.poll(() => events.some(r => r.phase === 'fetch-rejected' && r.duringTeardown === true)).toBe(true)
    expect(events.find(r => r.phase === 'fetch-rejected')!.id).toBe(failure.requests[0].id)
  } finally { release() }
})

test('network and JSON completion can precede a failed UI assertion', async ({ page }) => {
  const events: Evidence[] = [], milestones: Evidence[] = []
  await attachC4ConnectWitness(page, row => events.push(row), row => milestones.push(row))
  await page.route(origin + '/sales/delivery', route => route.fulfill({ contentType: 'text/html', body: '<main></main>' }))
  await page.route(origin + '/api/synthetic/app02c4/trips', route => route.fulfill({ json: [] }))
  await page.goto(origin + '/sales/delivery')
  markC4Connect(page, 'connect-start')
  await page.evaluate(async () => { await (await fetch('/api/synthetic/app02c4/trips')).json() })
  await expect.poll(() => events.some(r => r.phase === 'parse-complete') && events.some(r => r.phase === 'network-finished')).toBe(true)
  await expect(observeC4Assertion(page, 'initial-ar', () => expect(page.getByText('ready')).toBeVisible({ timeout: 100 }))).rejects.toThrow()
  const failure = milestones.find(r => r.phase === 'assertion-fail')!
  expect(failure.requests[0].phases).toEqual(expect.arrayContaining(['network-finished', 'parse-complete']))
  await page.evaluate(() => { document.querySelector('main')!.textContent = 'ready' })
  await observeC4Assertion(page, 'initial-ar', () => expect(page.getByText('ready')).toBeVisible())
  expect(milestones.at(-1)?.phase).toBe('assertion-pass')
  markC4Connect(page, 'teardown-start')
})
