import { appendFileSync, mkdirSync } from 'node:fs'
import { dirname, join } from 'node:path'
import type { Page, Request } from '@playwright/test'

// Exact synthetic C3 browser only. No body, address, bearer token, arbitrary URL,
// exception string or arbitrary header is written. Only validated generated IDs.
const idPattern = /^[a-f0-9]{32}$/
const commandPattern = /^[a-f0-9]{8}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{12}$/
const header = 'x-fmcg-d2-peer-witness'
type Milestone = 'click-start' | 'click-returned' | 'assertion-start' | 'assertion-pass' | 'assertion-fail' | 'teardown-start' | 'page-closed'
type Row = Record<string, unknown>
const installed = new WeakMap<Page, (phase: Milestone) => void>()
export function markShipTo(page: Page, phase: Milestone) { installed.get(page)?.(phase) }
export async function observeShipToAssertion(page: Page, assertion: () => Promise<void>) {
  markShipTo(page, 'assertion-start')
  try { await assertion(); markShipTo(page, 'assertion-pass') }
  catch (error) { markShipTo(page, 'assertion-fail'); throw error }
}

export async function installShipToWitness(page: Page) {
  const source = process.env.FMCG_C3_SHIPTO_SOURCE
  const runId = process.env.APP02C1_RUN_ID
  if (!source || process.platform !== 'win32' || process.env.GITHUB_ACTIONS !== 'true'
      || process.env.RUNNER_OS !== 'Windows' || process.env.FMCG_D2_PEER_WITNESS !== '1'
      || process.env.FMCG_C1_SHIPTO_WITNESS !== '1') return
  if (!/^[a-f0-9]{40}$/.test(source) || !idPattern.test(runId ?? '')) throw new Error('Invalid C3 witness identity')
  if (installed.has(page)) return
  const path = join(process.cwd(), 'test-results-app02c3', runId!, 'shipto-browser.ndjson')
  const write = (row: Row) => {
    try {
      mkdirSync(dirname(path), { recursive: true })
      appendFileSync(path, JSON.stringify({ schema: 'C3_SHIPTO_BROWSER_V1', source, runId,
        tenant: 'tenant-a', observedUtc: new Date().toISOString(), ...row }) + '\n', 'utf8')
    } catch { console.error('C3 ShipTo witness output unavailable') }
  }
  installed.set(page, phase => write({ phase }))
  page.on('close', () => markShipTo(page, 'page-closed'))
  function network(request: Request, phase: string, status?: number) {
    try {
      const id = request.headers()[header]
      const url = new URL(request.url())
      if (request.method() !== 'POST' || url.origin !== new URL(process.env.APP02C1_WEB_URL!).origin
          || url.pathname !== '/api/synthetic/app02c1/ship-to-selections' || !idPattern.test(id ?? '')) return
      const body = phase === 'network-start' ? request.postDataJSON() : null
      const commandId = typeof body?.commandId === 'string' && commandPattern.test(body.commandId) ? body.commandId : undefined
      write({ id, route: 'C1_SHIP_TO', phase, commandId, status })
    } catch { /* Missing evidence is not a successful command. */ }
  }
  page.on('request', request => network(request, 'network-start'))
  page.on('response', response => network(response.request(), 'network-headers', response.status()))
  page.on('requestfinished', request => network(request, 'network-finished'))
  page.on('requestfailed', request => network(request, 'network-failed'))
  page.on('console', message => {
    const prefix = 'C3_SHIPTO_FETCH '
    if (!message.text().startsWith(prefix)) return
    try {
      const row = JSON.parse(message.text().slice(prefix.length))
      if (typeof row.id !== 'string' || !idPattern.test(row.id) || !['fetch-start', 'fetch-headers', 'fetch-rejected', 'parse-start',
          'parse-complete', 'parse-rejected'].includes(row.phase)
          || !Number.isFinite(row.elapsedMs) || row.elapsedMs < 0) return
      const status = Number.isInteger(row.status) && row.status >= 100 && row.status <= 599 ? row.status : undefined
      const errorKind = ['AbortError', 'TimeoutError', 'TypeError', 'other'].includes(row.errorKind) ? row.errorKind : undefined
      write({ id: row.id, route: 'C1_SHIP_TO', phase: row.phase, elapsedMs: row.elapsedMs, status, errorKind })
    } catch { }
  })
  await page.addInitScript(() => {
    if (location.pathname !== '/sales/customers') return
    const original = window.fetch
    window.fetch = function(input, init) {
      if (typeof input !== 'string' || init?.method !== 'POST') return original.call(window, input, init)
      const url = new URL(input, location.href)
      if (url.origin !== location.origin || url.pathname !== '/api/synthetic/app02c1/ship-to-selections')
        return original.call(window, input, init)
      const id = crypto.randomUUID().replaceAll('-', '')
      const headers = new Headers(init.headers)
      headers.set('x-fmcg-d2-peer-witness', id)
      headers.set('x-fmcg-c1-shipto-stage', '1')
      const started = performance.now()
      const emit = (phase: string, extra: object = {}) => {
        try { console.debug('C3_SHIPTO_FETCH ' + JSON.stringify({ id, phase, elapsedMs: performance.now() - started, ...extra })) }
        catch { }
      }
      const errorKind = (error: unknown) => {
        const name = (error as {name?: string} | null)?.name
        return name && ['AbortError', 'TimeoutError', 'TypeError'].includes(name) ? name : 'other'
      }
      emit('fetch-start')
      // One original send; preserve request body, options, signal, promise and response.
      const result = original.call(window, input, { ...init, headers })
      void result.then(response => {
        emit('fetch-headers', { status: response.status })
        try {
          const json = response.json
          response.json = function(this: Response) {
            emit('parse-start')
            const parsed = json.call(this)
            void parsed.then(() => emit('parse-complete'), error => emit('parse-rejected', { errorKind: errorKind(error) }))
            return parsed
          }
        } catch { }
      }, error => emit('fetch-rejected', { errorKind: errorKind(error) }))
      return result
    }
  })
}
