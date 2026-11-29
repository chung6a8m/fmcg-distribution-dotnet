import { appendFileSync, mkdirSync } from 'node:fs'
import { dirname } from 'node:path'
import { randomUUID } from 'node:crypto'
import type { Page, Request, TestInfo } from '@playwright/test'

// Diagnostic only: fixed same-origin GETs. Never record URL, token, body,
// raw errors, or headers other than our generated ID. No raw Playwright trace.
type Row = Record<string, unknown>
type Milestone = 'navigation-start' | 'connect-start' | 'connect-click-returned' | 'connect-click-failed' | 'assertion-start' | 'assertion-pass' | 'assertion-fail' | 'teardown-start' | 'page-closed'
type Checkpoint = 'initial-ar' | 'reconnect-lookup' | 'recovery-ready' | 'peer-empty'
const installed = new WeakMap<Page, (phase: Milestone, checkpoint?: Checkpoint) => void>()

export function markC4Connect(page: Page, phase: Milestone, checkpoint?: Checkpoint) {
  installed.get(page)?.(phase, checkpoint)
}

// Rethrow the original assertion error; diagnostic failure must not turn it into a pass.
export async function observeC4Assertion(page: Page, checkpoint: Checkpoint, assertion: () => Promise<void>) {
  markC4Connect(page, 'assertion-start', checkpoint)
  try {
    await assertion()
    markC4Connect(page, 'assertion-pass', checkpoint)
  } catch (error) {
    markC4Connect(page, 'assertion-fail', checkpoint)
    throw error
  }
}
const routes = new Set(['C2_SESSION', 'C4_TRIPS', 'C4_LINES', 'C4_AR', 'C4_CASES'])
const prefix = 'C4_CONNECT_FETCH '
const header = 'x-fmcg-d2-peer-witness'

export async function installC4ConnectWitness(page: Page, slot: string, info: TestInfo) {
  const source = process.env.FMCG_C4_CONNECT_SOURCE
  const runId = process.env.APP02C1_RUN_ID
  if (!source || process.env.GITHUB_ACTIONS !== 'true' || process.env.RUNNER_OS !== 'Windows'
      || process.platform !== 'win32' || process.env.FMCG_D2_PEER_WITNESS !== '1') return
  if (!/^[a-f0-9]{40}$/.test(source) || !/^[a-f0-9]{32}$/.test(runId ?? '') || !['A', 'B'].includes(slot))
    throw new Error('Invalid C.4 diagnostic identity')
  if (installed.has(page)) return
  const tenant = slot === 'A' ? 'tenant-a' : 'tenant-b'
  const write = (kind: 'http' | 'milestones', row: Row) => {
    try {
      const output = info.outputPath('c4-connect-' + kind + '.ndjson')
      mkdirSync(dirname(output), { recursive: true })
      const line = JSON.stringify({ schema: kind === 'http' ? 'C4_CONNECT_BROWSER_V1' : 'C4_CONNECT_MILESTONE_V1',
        source, runId, tenant, observedUtc: new Date().toISOString(), ...row })
      appendFileSync(output, line + '\n', 'utf8')
      console.log((kind === 'http' ? 'C4_BROWSER_HTTP ' : 'C4_BROWSER_MILESTONE ') + line)
    } catch { console.error('C4 diagnostic evidence write unavailable') }
  }
  await attachC4ConnectWitness(page, row => write('http', row), row => write('milestones', row))
}

// Also exercised by a separate mocked-browser regression, never by the original baseline arm.
export async function attachC4ConnectWitness(page: Page, write: (row: Row) => void, milestone: (row: Row) => void) {
  if (installed.has(page)) return
  const pageId = randomUUID().replaceAll('-', '')
  let connection = 0
  let teardown = false
  const state = new Map<string, { route: string, phases: Set<string> }>()
  const record = (row: Row) => {
    const id = row.id as string
    let item = state.get(id)
    if (!item) {
      item = { route: row.route as string, phases: new Set() }
      state.set(id, item)
    }
    item.phases.add(row.phase as string)
    write({ pageId, connection, duringTeardown: teardown, ...row })
  }
  const mark = (phase: Milestone, checkpoint?: Checkpoint) => {
    if (phase === 'connect-start') connection++
    if (phase === 'teardown-start') teardown = true
    const requests = [...state].map(([id, item]) => ({ id, route: item.route,
      phases: [...item.phases].sort() }))
    // A snapshot is only of observed events. A pending request with no later terminal
    // marker remains unknown; never manufacture an abort from a missing event.
    milestone({ pageId, connection, phase, checkpoint, utc: new Date().toISOString(), requests })
  }
  installed.set(page, mark)
  page.on('close', () => mark('page-closed'))
  page.on('console', message => {
    const value = message.text()
    if (!value.startsWith(prefix)) return
    try {
      const row = JSON.parse(value.slice(prefix.length))
      if (typeof row.id !== 'string' || !/^[a-f0-9]{32}$/.test(row.id) || !routes.has(row.route)
          || !['fetch-start', 'fetch-headers', 'fetch-rejected', 'parse-start', 'parse-complete', 'parse-rejected'].includes(row.phase)
          || typeof row.utc !== 'string' || !Number.isFinite(Date.parse(row.utc))
          || typeof row.elapsedMs !== 'number' || !Number.isFinite(row.elapsedMs) || row.elapsedMs < 0) return
      const status = Number.isInteger(row.status) && row.status >= 100 && row.status <= 599 ? row.status : undefined
      const errorKind = ['AbortError', 'TimeoutError', 'TypeError', 'other'].includes(row.errorKind) ? row.errorKind : undefined
      record({ id: row.id, route: row.route, phase: row.phase, utc: new Date(row.utc).toISOString(),
        elapsedMs: row.elapsedMs, status, errorKind })
    } catch { /* Do not forward arbitrary browser console text. */ }
  })
  function network(request: Request, phase: string, status?: number) {
    const id = request.headers()[header]
    if (request.method() !== 'GET' || !id || !/^[a-f0-9]{32}$/.test(id)) return
    const path = new URL(request.url()).pathname
    const match = /^\/api\/synthetic\/app02c4\/trips\/[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\/(lines|ar|cases)$/.exec(path)
    const route = path === '/api/synthetic/app02c2/session' ? 'C2_SESSION'
      : path === '/api/synthetic/app02c4/trips' ? 'C4_TRIPS' : match ? 'C4_' + match[1].toUpperCase() : null
    if (route) record({ id, route, phase, utc: new Date().toISOString(), status })
  }
  page.on('request', request => network(request, 'network-start'))
  page.on('response', response => network(response.request(), 'network-headers', response.status()))
  page.on('requestfinished', request => network(request, 'network-finished'))
  page.on('requestfailed', request => network(request, 'network-failed'))

  await page.addInitScript(() => {
    if (location.pathname !== '/sales/delivery') return
    const original = window.fetch
    window.fetch = function(input, init) {
      // Preserve the exact signal, options, original promise and response.
      if (typeof input !== 'string' || (init?.method ?? 'GET') !== 'GET')
        return original.call(window, input, init)
      const url = new URL(input, location.href)
      if (url.origin !== location.origin) return original.call(window, input, init)
      const match = /^\/api\/synthetic\/app02c4\/trips\/[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\/(lines|ar|cases)$/.exec(url.pathname)
      const route = url.pathname === '/api/synthetic/app02c2/session' ? 'C2_SESSION'
        : url.pathname === '/api/synthetic/app02c4/trips' ? 'C4_TRIPS' : match ? 'C4_' + match[1].toUpperCase() : null
      if (!route) return original.call(window, input, init)
      const id = crypto.randomUUID().replaceAll('-', '')
      const headers = new Headers(init?.headers)
      headers.set('x-fmcg-d2-peer-witness', id)
      const started = performance.now()
      const emit = (phase: string, details: object = {}) => {
        try {
          console.debug('C4_CONNECT_FETCH ' + JSON.stringify({ id, route, phase,
            utc: new Date().toISOString(), elapsedMs: performance.now() - started, ...details }))
        } catch { /* Witness cannot change outcome. */ }
      }
      emit('fetch-start')
      const result = original.call(window, input, { ...init, headers })
      const errorKind = (error: unknown) => {
        const name = (error as { name?: string } | null)?.name
        return name && ['AbortError', 'TimeoutError', 'TypeError'].includes(name) ? name : 'other'
      }
      void result.then(response => {
        emit('fetch-headers', { status: response.status })
        // Observe the application's actual JSON consumption. Do not clone, read,
        // replace the Response, await a second body, or return a different promise.
        try {
          const json = response.json
          response.json = function(this: Response) {
            emit('parse-start')
            const parsed = json.call(this)
            void parsed.then(() => emit('parse-complete'),
              error => emit('parse-rejected', { errorKind: errorKind(error) }))
            return parsed
          }
        } catch { /* Missing evidence, not a changed request outcome. */ }
      }, error => emit('fetch-rejected', { errorKind: errorKind(error) }))
      return result
    }
  })
}
