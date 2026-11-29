import { appendFileSync, mkdirSync, writeFileSync } from 'node:fs'
import { dirname } from 'node:path'
import { randomUUID } from 'node:crypto'
import type { APIResponse, Page, Request, TestInfo } from '@playwright/test'

const header = 'x-fmcg-d2-peer-witness'
type Row = Record<string, unknown>
type DirectRoute = 'C2_CONFIRM' | 'C2_ORDERS'
type Milestone = 'load-click-start' | 'load-assertion-start' | 'load-assertion-pass' | 'load-assertion-fail' | 'controlled-failure'

export function routeLabel(method: string, path: string): string | undefined {
  if (method === 'POST') {
    if (path === '/api/synthetic/app02c3/load') return 'C3_LOAD'
    if (path === '/api/synthetic/app02c2/confirm') return 'C2_CONFIRM'
    if (path === '/api/synthetic/app02c2/drafts') return 'C2_DRAFT'
    if (path === '/api/synthetic/app02c2/reserve') return 'C2_RESERVE'
  }
  if (method === 'GET') {
    if (path === '/api/synthetic/app02c2/session') return 'C2_SESSION'
    if (path === '/api/synthetic/app02c2/catalog') return 'C2_CATALOG'
    if (path === '/api/synthetic/app02c2/orders') return 'C2_ORDERS'
    if (path === '/api/synthetic/app02c3/trips') return 'C3_TRIPS'
    if (/^\/api\/synthetic\/app02c3\/trips\/[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\/rights$/.test(path)) return 'C3_RIGHTS'
  }
}

export async function installF05LoadWitness(page: Page, info: TestInfo) {
  const source = process.env.FMCG_DEV_F05_SOURCE
  const runId = process.env.APP02C1_RUN_ID
  const handoff = process.env.FMCG_DEV_F05_PRIVATE_HANDOFF
  if (!source || !handoff || process.env.FMCG_DEV_F05_WITNESS !== '1' ||
      process.platform !== 'win32' || process.env.GITHUB_ACTIONS !== 'true' || process.env.RUNNER_OS !== 'Windows') return
  if (!/^[a-f0-9]{40}$/.test(source) || !/^[a-f0-9]{32}$/.test(runId ?? '')) throw new Error('Invalid F05 witness identity')
  const output = info.outputPath('f05-load-browser.ndjson')
  const write = (row: Row) => {
    try {
      const line = JSON.stringify({ schema: 'DEV_F05_LOAD_BROWSER_V1', source, runId,
        tenant: 'tenant-a', utc: new Date().toISOString(), ...row })
      mkdirSync(dirname(output), { recursive: true })
      appendFileSync(output, line + '\n', 'utf8')
      console.log('F05_LOAD_BROWSER ' + line)
    } catch { /* Missing evidence, not a changed business result. */ }
  }
  const base = new URL(process.env.APP02C1_WEB_URL!).origin
  let captured = false
  function network(request: Request, phase: string, status?: number) {
    try {
      const url = new URL(request.url())
      if (url.origin !== base) return
      const route = routeLabel(request.method(), url.pathname)
      const id = request.headers()[header]
      if (!route || !id || !/^[a-f0-9]{32}$/.test(id)) return
      write({ id, route, phase, status })
      if (phase === 'network-start' && route === 'C3_LOAD') {
        if (captured) { write({ id, route, phase: 'additional-load-observed' }); return }
        // Only two canonical GUIDs in an outside-workspace handoff, never
        // raw body or credentials; no business identifiers in uploaded witness.
        const body = request.postDataJSON() as { commandId?: unknown, tripId?: unknown }
        const canonical = (value: unknown) => typeof value === 'string' &&
          /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i.test(value)
          ? value.replaceAll('-', '').toLowerCase() : null
        const command = canonical(body.commandId), trip = canonical(body.tripId)
        if (command && trip) {
          writeFileSync(handoff!, command + '|' + trip, { flag: 'wx', encoding: 'utf8' })
          captured = true
          write({ id, route, phase: 'private-handoff-captured' })
        } else write({ id, route, phase: 'private-handoff-unavailable' })
      }
    } catch { /* Never emit raw error or body. */ }
  }
  page.on('request', req => network(req, 'network-start'))
  page.on('response', res => network(res.request(), 'network-headers', res.status()))
  page.on('requestfinished', req => network(req, 'network-finished'))
  page.on('requestfailed', req => network(req, 'network-failed'))
  page.on('close', () => write({ phase: 'page-closed' }))
  await page.addInitScript(installF05FetchHeaders)
  return {
    mark: (phase: Milestone) => write({ phase }),
    async direct(route: DirectRoute, auth: Record<string, string>, send: (headers: Record<string, string>) => Promise<APIResponse>) {
      const id = randomUUID().replaceAll('-', '')
      const start = performance.now()
      write({ id, route, phase: 'direct-start' })
      try {
        const response = await send({ ...auth, [header]: id })
        write({ id, route, phase: 'direct-response', status: response.status(), elapsedMs: performance.now() - start })
        return response
      } catch (error) {
        write({ id, route, phase: 'direct-failure', elapsedMs: performance.now() - start })
        throw error
      }
    }
  }
}

// Self-contained for Playwright serialization; this same function is regression-tested.
export function installF05FetchHeaders() {
  if (location.pathname !== '/sales' && !location.pathname.startsWith('/sales/')) return
  const original = window.fetch
  window.fetch = function(input, init) {
    if (typeof input !== 'string') return original.call(window, input, init)
    let headers: Headers | undefined
    try {
      const url = new URL(input, location.href)
      const method = init?.method ?? 'GET'
      const posts = ['/api/synthetic/app02c3/load', '/api/synthetic/app02c2/confirm', '/api/synthetic/app02c2/drafts', '/api/synthetic/app02c2/reserve']
      const gets = ['/api/synthetic/app02c2/session', '/api/synthetic/app02c2/catalog', '/api/synthetic/app02c2/orders', '/api/synthetic/app02c3/trips']
      const rights = /^\/api\/synthetic\/app02c3\/trips\/[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\/rights$/.test(url.pathname)
      if (url.origin === location.origin &&
          ((method === 'POST' && posts.includes(url.pathname)) || (method === 'GET' && (gets.includes(url.pathname) || rights)))) {
        headers = new Headers(init?.headers)
        headers.set('x-fmcg-d2-peer-witness', crypto.randomUUID().replaceAll('-', ''))
      }
    } catch { headers = undefined }
    // Exactly one invocation, original promise, signal, body and response.
    return headers ? original.call(window, input, { ...init, headers }) : original.call(window, input, init)
  }
}
