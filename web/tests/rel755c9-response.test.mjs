import assert from 'node:assert/strict'
import test from 'node:test'
import { EventEmitter } from 'node:events'
import { deliveryMode, observeProxyDelivery } from '../ci/rel755c9-response.mjs'

const identity = { id: 'a'.repeat(32), route: 'C1_SESSION' }
const env = { GITHUB_ACTIONS:'true', RUNNER_ENVIRONMENT:'github-hosted', RUNNER_OS:'Windows',
  GITHUB_EVENT_NAME:'pull_request', FMCG_DEV_HTTP_PROXY:'1', FMCG_REL755C8_WITNESS:'1', FMCG_REL755C9_MODE:'inline' }

test('only the explicitly fenced hosted arm is admitted', () => {
  assert.equal(deliveryMode(env,'win32'),'inline')
  assert.equal(deliveryMode({...env,FMCG_REL755C9_MODE:'buffered'},'win32'),'buffered')
  assert.equal(deliveryMode(env,'linux'),null)
  for (const [key,value] of [['GITHUB_ACTIONS','false'],['RUNNER_ENVIRONMENT','self-hosted'],
    ['GITHUB_EVENT_NAME','push'],['FMCG_REL755C8_WITNESS','0'],['FMCG_REL755C9_MODE','unknown']])
    assert.equal(deliveryMode({...env,[key]:value},'win32'),null)
})

test('one original write/end, backpressure and drain retained, no body in witness', async () => {
  const res = new EventEmitter(), calls = [], logs = []
  res.writableLength = 9
  res.writableNeedDrain = true
  res.write = function (...args) { assert.equal(this,res); calls.push(['write',...args]); return false }
  res.end = function (...args) { assert.equal(this,res); calls.push(['end',...args]); this.emit('finish'); return this }
  const trace = observeProxyDelivery(res,identity,'inline',row => logs.push(row))
  const op = trace.begin('log-ingress'); trace.end(op,'log-ingress')
  const callback = () => {}
  assert.equal(res.write('private-body','utf8',callback),false)
  res.emit('drain')
  assert.equal(res.end(Buffer.from('end-secret')),res)
  res.emit('close')
  await new Promise(resolve => setImmediate(resolve))
  assert.deepEqual(calls,[['write','private-body','utf8',callback],['end',Buffer.from('end-secret')]])
  assert.equal(logs.length,1)
  assert.doesNotMatch(logs[0],/private-body|end-secret/)
  const row = JSON.parse(logs[0].slice('REL755C9_PROXY '.length))
  assert.equal(row.id,identity.id)
  assert.equal(row.disposition,'client-finish')
  assert.equal(row.rows.find(x=>x.label==='response-write'&&x.stage==='operation-start').bytes,12)
  assert.equal(row.rows.find(x=>x.label==='response-write'&&x.stage==='operation-end').outcome,'backpressure')
  assert.ok(row.rows.some(x=>x.stage==='response-drain'))
  assert.ok(row.rows.some(x=>x.label==='response-end'&&x.stage==='operation-end'))
})

test('the original throw is preserved and close-only snapshot is retained', async () => {
  const res = new EventEmitter(), logs = [], fault = new Error('private-message')
  res.write = () => { throw fault }
  res.end = () => res
  observeProxyDelivery(res,identity,'buffered',row=>logs.push(row))
  assert.throws(()=>res.write('secret'),error=>error===fault)
  res.emit('close')
  await new Promise(resolve=>setImmediate(resolve))
  const row=JSON.parse(logs[0].slice('REL755C9_PROXY '.length))
  assert.equal(row.disposition,'client-close')
  assert.equal(row.rows.find(x=>x.stage==='operation-end').outcome,'fault')
  assert.doesNotMatch(logs[0],/private-message|secret/)
})
