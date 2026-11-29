import { appendFileSync, mkdirSync } from 'node:fs'
import { dirname } from 'node:path'
import type { Page, Request, TestInfo } from '@playwright/test'

// Diagnostic only: fixed same-origin GETs. Never record URL, token, body,
// raw errors, or headers other than our generated ID. No raw Playwright trace.
const installed = new WeakSet<Page>()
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
  installed.add(page)
  const output = info.outputPath('c4-connect-http.ndjson')
  const tenant = slot === 'A' ? 'tenant-a' : 'tenant-b'
  const record = (row: object) => {
    try {
      mkdirSync(dirname(output), { recursive: true })
      const line = JSON.stringify({ schema: 'C4_CONNECT_BROWSER_V1', source, runId, tenant,
        observedUtc: new Date().toISOString(), ...row })
      appendFileSync(output, line + '\n', 'utf8')
      console.log('C4_BROWSER_HTTP ' + line)
    } catch { console.error('C4 diagnostic evidence write unavailable') }
  }
  page.on('console', message => {
    const value = message.text()
    if (!value.startsWith(prefix)) return
    try {
      const row = JSON.parse(value.slice(prefix.length))
      if (typeof row.id !== 'string' || !/^[a-f0-9]{32}$/.test(row.id) || !routes.has(row.route)
          || !['fetch-start', 'fetch-headers', 'fetch-rejected'].includes(row.phase)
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
      void result.then(response => emit('fetch-headers', { status: response.status }),
        error => emit('fetch-rejected', { errorKind: ['AbortError', 'TimeoutError', 'TypeError'].includes(error?.name) ? error.name : 'other' }))
      return result
    }
  })
}
