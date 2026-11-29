import assert from 'node:assert/strict'
import test from 'node:test'
import { resumeIdentity, isResumeProxyEnabled, resumeProxyPort } from '../ci/dev-http-proxy.mjs'
const id = 'a'.repeat(32)
const req = (method,url,correlation=id) => ({method,url,headers:{'x-fmcg-d2-peer-witness':correlation}})
test('fixed labels, no identifiers or query values', () => {
  assert.deepEqual(resumeIdentity(req('GET','/api/synthetic/app02d2/sales/private-producer/private-command?tripId=secret')), {id,route:'D2_LOOKUP'})
  assert.deepEqual(resumeIdentity(req('POST','/api/synthetic/app02c2/reserve')), {id,route:'C2_RESERVE'})
  assert.deepEqual(resumeIdentity(req('GET','/api/synthetic/app02c1/session')), {id,route:'C1_SESSION'})
  assert.deepEqual(resumeIdentity(req('GET','/api/synthetic/app02c2/session')), {id,route:'C2_SESSION'})
  assert.deepEqual(resumeIdentity(req('GET','/api/synthetic/app02c2/catalog')), {id,route:'C2_CATALOG'})
  assert.deepEqual(resumeIdentity(req('GET','/api/synthetic/app02c2/orders')), {id,route:'C2_ORDERS'})
  assert.deepEqual(resumeIdentity(req('GET','/api/synthetic/app02c3/trips')), {id,route:'C3_TRIPS'})
  assert.deepEqual(resumeIdentity(req('GET','/api/synthetic/app02c3/trips/11111111-1111-1111-1111-111111111111/rights?secret=x')), {id,route:'C3_RIGHTS'})
  assert.equal(resumeIdentity(req('GET','/api/synthetic/app02c3/trips/private/rights')), null)
  assert.deepEqual(resumeIdentity(req('GET','/api/synthetic/app02c4/trips')), {id,route:'C4_TRIPS'})
  for (const part of ['lines','ar','cases'])
    assert.deepEqual(resumeIdentity(req('GET','/api/synthetic/app02c4/trips/11111111-1111-1111-1111-111111111111/'+part+'?private=value')), {id,route:'C4_'+part.toUpperCase()})
  assert.equal(resumeIdentity(req('GET','/api/synthetic/app02c4/trips/private/ar')), null)
  assert.equal(resumeIdentity(req('POST','/api/synthetic/app02c4/trips')), null)
  assert.equal(resumeIdentity(req('GET','/api/synthetic/app02d2/sales/a/b/c')), null)
  assert.equal(resumeIdentity(req('GET','/api/synthetic/app02c2/reserve')), null)
  assert.equal(resumeIdentity(req('GET','/health/live')), null)
  assert.equal(resumeIdentity(req('GET','/api/synthetic/app02c1/session','secret')), null)
})
test('fixed Windows hosted opt-in and strict port', () => {
  const env = {FMCG_DEV_HTTP_PROXY:'1',GITHUB_ACTIONS:'true',RUNNER_OS:'Windows'}
  assert.equal(isResumeProxyEnabled(env,'win32'),true)
  assert.equal(isResumeProxyEnabled(env,'linux'),false)
  assert.equal(isResumeProxyEnabled({...env,FMCG_DEV_HTTP_PROXY:'0'},'win32'),false)
  assert.equal(resumeProxyPort(['5173']),5173)
  for (const args of [['5116'],['5173','--config'],['1'],['05173']]) assert.throws(()=>resumeProxyPort(args))
})
