import { appendFileSync, mkdirSync } from 'node:fs'
import { join } from 'node:path'
import { randomUUID } from 'node:crypto'
import type { Page, Request } from '@playwright/test'

type Row = Record<string, unknown>
type Slot = 'A' | 'B'
type Arm = 'primary' | 'secondary'
type Mark = (phase: string) => void
const header = 'x-fmcg-d2-peer-witness'
const prefix = 'F23209B_CONNECT_FETCH '
const routes = new Set(['C1_SESSION', 'D2_TRIPS'])
const fetchPhases = ['fetch-start', 'fetch-headers', 'fetch-rejected', 'parse-start', 'parse-complete', 'parse-rejected']

// Test-only wrapper, limited to the original two concurrent connect GETs.
// No credentials, URL, payload, response body, error message or storage data
// is written. Preserve signal, cache, redirect, original promise and Response.
export async function installD2ConnectWitness(page: Page, slot: Slot, arm: Arm): Promise<Mark> {
  const source = process.env.FMCG_F23209_CONNECT_SOURCE
  const runId = process.env.APP02C1_RUN_ID
  const directory = process.env.APP02D2_CHECKPOINTS
  if (!source || process.env.GITHUB_ACTIONS !== 'true' || process.env.RUNNER_OS !== 'Windows'
      || process.platform !== 'win32' || process.env.FMCG_F23209_WITNESS !== '1'
      || process.env.FMCG_D2_PEER_WITNESS !== '1'
      || !/^[a-f0-9]{40}$/.test(source) || !/^[a-f0-9]{32}$/.test(runId ?? '') || !directory) return () => {}
  const pageId = randomUUID().replaceAll('-', '')
  const output = join(directory, '..', 'connect-witness')
  const path = join(output, 'f23209b-connect-' + slot + '-' + arm + '.ndjson')
  let ordinal = 0
  const write = (row: Row) => {
    try {
      mkdirSync(output, { recursive: true })
      appendFileSync(path, JSON.stringify({ schema: 'F23209B_CONNECT_V1',
        source, runId, checkoutSha: process.env.GITHUB_SHA, githubRun: process.env.GITHUB_RUN_ID,
        attempt: process.env.GITHUB_RUN_ATTEMPT, tenant: slot === 'A' ? 'tenant-a' : 'tenant-b',
        arm, pageId, ordinal: ++ordinal, observedUtc: new Date().toISOString(), ...row }) + '\n', 'utf8')
    } catch { /* Incomplete diagnostic evidence must not change the test. */ }
  }
  const mark: Mark = phase => write({ kind: 'milestone', phase })
  page.on('close', () => mark('page-closed'))
  page.on('console', message => {
    const line = message.text()
    if (!line.startsWith(prefix)) return
    try {
      const row = JSON.parse(line.slice(prefix.length))
      if (typeof row.id !== 'string' || !/^[a-f0-9]{32}$/.test(row.id)
          || !routes.has(row.route) || !fetchPhases.includes(row.phase)
          || typeof row.utc !== 'string' || !Number.isFinite(Date.parse(row.utc))
          || typeof row.elapsedMs !== 'number' || !Number.isFinite(row.elapsedMs) || row.elapsedMs < 0) return
      const status = Number.isInteger(row.status) && row.status >= 100 && row.status <= 599 ? row.status : undefined
      const errorKind = ['AbortError', 'TimeoutError', 'TypeError', 'other'].includes(row.errorKind) ? row.errorKind : undefined
      write({ kind: 'fetch', id: row.id, route: row.route, phase: row.phase, utc: row.utc,
        elapsedMs: row.elapsedMs, status, errorKind })
    } catch { /* No arbitrary console text. */ }
  })
  function network(request: Request, phase: string, status?: number) {
    try {
      const id = request.headers()[header]
      const url = new URL(request.url())
      if (request.method() !== 'GET' || !id || !/^[a-f0-9]{32}$/.test(id)
          || url.origin !== process.env.APP02C1_WEB_URL) return
      const route = url.pathname === '/api/synthetic/app02c1/session' ? 'C1_SESSION'
        : url.pathname === '/api/synthetic/app02d2/trips' ? 'D2_TRIPS' : null
      if (route) write({ kind: 'network', id, route, phase, status })
    } catch { /* Missing diagnostic only. */ }
  }
  page.on('request', request => network(request, 'network-start'))
  page.on('response', response => network(response.request(), 'network-headers', response.status()))
  page.on('requestfinished', request => network(request, 'network-finished'))
  page.on('requestfailed', request => network(request, 'network-failed'))

  try {
    await page.addInitScript(() => {
      if (location.pathname !== '/sales/b-sale') return
      const original = window.fetch
      window.fetch = function(input, init) {
        if (typeof input !== 'string' || (init?.method ?? 'GET') !== 'GET')
          return original.call(window, input, init)
        const url = new URL(input, location.href)
        const route = url.pathname === '/api/synthetic/app02c1/session' ? 'C1_SESSION'
          : url.pathname === '/api/synthetic/app02d2/trips' ? 'D2_TRIPS' : null
        if (url.origin !== location.origin || !route) return original.call(window, input, init)
        const id = crypto.randomUUID().replaceAll('-', '')
        const headers = new Headers(init?.headers)
        headers.set('x-fmcg-d2-peer-witness', id)
        const started = performance.now()
        const emit = (phase: string, details: object = {}) => {
          try {
            console.debug('F23209B_CONNECT_FETCH ' + JSON.stringify({ id, route, phase,
              utc: new Date().toISOString(), elapsedMs: performance.now() - started, ...details }))
          } catch { /* No change to request outcome. */ }
        }
        const errorKind = (error: unknown) => {
          const name = (error as { name?: string } | null)?.name
          return name && ['AbortError', 'TimeoutError', 'TypeError'].includes(name) ? name : 'other'
        }
        emit('fetch-start')
        const result = original.call(window, input, { ...init, headers })
        void result.then(response => {
          emit('fetch-headers', { status: response.status })
          try {
            const json = response.json
            response.json = function(this: Response) {
              emit('parse-start')
              const parsed = json.call(this)
              void parsed.then(() => emit('parse-complete'),
                error => emit('parse-rejected', { errorKind: errorKind(error) }))
              return parsed
            }
          } catch { /* Never consume or clone the response. */ }
        }, error => emit('fetch-rejected', { errorKind: errorKind(error) }))
        return result
      }
    })
    mark('installed')
  } catch { mark('install-failed') }
  return mark
}
