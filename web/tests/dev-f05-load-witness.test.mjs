import assert from 'node:assert/strict'
import test from 'node:test'
import vm from 'node:vm'
import { installF05FetchHeaders, routeLabel } from '../e2e-dev-f05/load-witness.ts'

test('fixed F05 labels never include trip or query values', () => {
  assert.equal(routeLabel('POST', '/api/synthetic/app02c3/load'), 'C3_LOAD')
  assert.equal(routeLabel('GET', '/api/synthetic/app02c3/trips/11111111-1111-1111-1111-111111111111/rights'), 'C3_RIGHTS')
  assert.equal(routeLabel('GET', '/api/synthetic/app02c3/trips/private/rights'), undefined)
  assert.equal(routeLabel('GET', '/api/synthetic/app02c3/load'), undefined)
  assert.equal(routeLabel('POST', '/api/synthetic/app02c4/deliver'), undefined)
  assert.equal(routeLabel('GET', '/api/synthetic/app02c2/orders'), 'C2_ORDERS')
})

test('original fetch invoked once with same promise, body, signal and credentials', async () => {
  const location = new URL('http://127.0.0.1:5200/sales')
  const originalPromise = Promise.resolve({status: 200})
  const calls = []
  const window = { fetch(input, init) { calls.push({input, init, self: this}); return originalPromise } }
  vm.runInNewContext('(' + installF05FetchHeaders.toString() + ')()', {
    window, location, URL, Headers,
    crypto: { randomUUID: () => 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa' }
  })
  const signal = new AbortController().signal
  const init = { method: 'POST', signal, body: '{"commandId":"private"}',
    headers: { authorization: 'Bearer private' } }
  assert.strictEqual(window.fetch('/api/synthetic/app02c3/load', init), originalPromise)
  assert.equal(calls.length, 1)
  assert.strictEqual(calls[0].self, window)
  assert.strictEqual(calls[0].init.signal, signal)
  assert.equal(calls[0].init.body, init.body)
  assert.equal(calls[0].init.headers.get('authorization'), 'Bearer private')
  assert.equal(calls[0].init.headers.get('x-fmcg-d2-peer-witness'), 'aaaaaaaaaaaa4aaa8aaaaaaaaaaaaaaa')
  assert.equal(init.headers['x-fmcg-d2-peer-witness'], undefined)
  assert.strictEqual(window.fetch('https://other.example/api/synthetic/app02c3/load', init), originalPromise)
  assert.strictEqual(calls[1].init, init)
  assert.strictEqual(window.fetch('/api/synthetic/app02c4/deliver', init), originalPromise)
  assert.strictEqual(calls[2].init, init)
  assert.equal(calls.length, 3)
})

test('non-sales navigation does not install a fetch wrapper', () => {
  const original = () => Promise.resolve()
  const window = { fetch: original }
  vm.runInNewContext('(' + installF05FetchHeaders.toString() + ')()', {
    window, location: new URL('http://127.0.0.1:5200/dev'), URL, Headers
  })
  assert.strictEqual(window.fetch, original)
})
