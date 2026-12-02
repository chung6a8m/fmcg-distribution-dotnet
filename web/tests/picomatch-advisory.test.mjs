import assert from 'node:assert/strict'
import { createHash } from 'node:crypto'
import { readFileSync } from 'node:fs'
import { test } from 'node:test'

// OWN-ISSUE59-B-20261119: an expiring, source-only withdrawn-advisory
// classification, NOT a patched picomatch. Never suppress npm audit.
const lockSource = readFileSync(new URL('../package-lock.json', import.meta.url), 'utf8')
const pkgSource = readFileSync(new URL('../package.json', import.meta.url), 'utf8')
const lock = JSON.parse(lockSource)
const pkg = JSON.parse(pkgSource)
const policy = JSON.parse(readFileSync(
  new URL('../../docs/security/issue59-conditional-risk-policy.json', import.meta.url), 'utf8'))
const decision = readFileSync(
  new URL('../../docs/decisions/owner-issue59-conditional-risk-reclassification-2026-11-19.md', import.meta.url),
  'utf8')
const soloOwnerDecision = readFileSync(
  new URL('../../docs/decisions/owner-issue59-solo-owner-security-acceptance-2026-11-19.md', import.meta.url),
  'utf8')

const graphApproval = JSON.parse(readFileSync(
  new URL('../../docs/security/issue59-pr225-graph-approval.json', import.meta.url), 'utf8'))
const graphDecision = readFileSync(
  new URL('../../docs/decisions/owner-issue59-solo-owner-pr225-2026-12-02.md', import.meta.url), 'utf8')
const GRAPH_DECISION = 'OWN-ISSUE59-SOLO-OWNER-PR225-20261202'

const DECISION = 'OWN-ISSUE59-B-20261119'
const SOLO_DECISION = 'OWN-ISSUE59-SOLO-OWNER-20261119'
const EXPIRY_UTC = '2026-12-19T00:00:00Z'
const OFFICIAL = {
  path: 'node_modules/picomatch',
  version: '4.0.7',
  resolved: 'https://registry.npmjs.org/picomatch/-/picomatch-4.0.7.tgz',
  integrity: 'sha512-qcJu88Q2IWqJsDD529JKMdwGm/dvInW4HvQnRwiH9JtihJvzGOscDtHE3x1pBKeUOTysQ8kVmLnJ2kJu7yhcGA==',
  devOnly: true
}


/**
 * C59-B01: Owner B accepts a reviewed, exact dependency graph, not merely
 * the picomatch node in isolation. PR225 has a separate explicit Owner
 * exception for the exact Terser-only lockfile update. PR61 remains historical.
 * Any manifest OR transitive lockfile byte drift still fails closed; a future
 * graph/risk change requires a new express security reassessment.
 */
const FROZEN_GIT_BLOBS = {
  manifest: '2ed2fb8337d5c93bcb524ace36b5c2a06437fe54',
  lockfile: '9b1c0ca7ffb1d16a8fe208cb99f198d81eff4c06'
}

function gitBlobSha(text) {
  const bytes = Buffer.from(text, 'utf8')
  return createHash('sha1').update('blob ' + bytes.length + '\0').update(bytes).digest('hex')
}

function verifyFrozenDependencyGraph(manifestText, lockText) {
  assert.equal(gitBlobSha(manifestText), FROZEN_GIT_BLOBS.manifest,
    'Any web/package.json drift requires new explicit security reclassification review')
  assert.equal(gitBlobSha(lockText), FROZEN_GIT_BLOBS.lockfile,
    'Any web/package-lock.json drift (including transitive changes) requires new explicit security review')
}

test('C59-B01: the entire reviewed manifest and transitive lockfile are immutable', () => {
  verifyFrozenDependencyGraph(pkgSource, lockSource)
})

test('C59-B01 negative cases: unrelated transitive and manifest drift DENIED', () => {
  assert.ok(lock.packages['node_modules/tinyglobby'], 'Expected reviewed transitive dependency')
  const shifted = structuredClone(lock)
  shifted.packages['node_modules/tinyglobby'].integrity = 'sha512-UNREVIEWED'
  assert.throws(() => verifyFrozenDependencyGraph(pkgSource, JSON.stringify(shifted)))
  assert.throws(() => verifyFrozenDependencyGraph(pkgSource, lockSource + '\n'))
  assert.throws(() => verifyFrozenDependencyGraph(pkgSource.replace('"19.3.1"', '"19.3.2"'), lockSource))
})

function verifyGraphApproval(record, nowMs = Date.now()) {
  assert.equal(record.schema, 'ISSUE59_SCOPED_GRAPH_REAPPROVAL_V1')
  assert.equal(record.decisionId, GRAPH_DECISION)
  assert.equal(record.priorDecisionId, SOLO_DECISION)
  assert.equal(record.prNumber, 225)
  assert.equal(record.issueNumber, 59)
  assert.equal(record.reviewedSourceHead, 'e85185dd092d8ce198148a2f96ff48bf4a3940bd')
  assert.equal(record.ownerDecision, 'EXPLICIT_SOLO_OWNER_SECURITY_RISK_ACCEPTANCE')
  assert.equal(record.scope, 'APP00A_SYNTHETIC_CI_BUILD_TOOLS_ONLY')
  assert.equal(record.expiresAtUtc, EXPIRY_UTC, 'No automatic expiry extension')
  assert.ok(Number.isFinite(nowMs) && nowMs < Date.parse(EXPIRY_UTC), 'PR225 risk acceptance EXPIRED')
  assert.equal(record.advisoryId, 'GHSA-fc5q-39xc-vjpf')
  assert.equal(record.softwareState, 'UNPATCHED_NO_PATCH_CLAIM')
  assert.deepEqual(record.reviewSeparationException, {
    gate: 'C59-B06',
    scope: 'PR225_EXACT_GRAPH_SOURCE_ONLY',
    reviewType: 'SOLO_OWNER_RISK_ACCEPTANCE_NOT_INDEPENDENT_SECURITY_REVIEW',
    independentApprovalRecorded: false,
    ownerAcceptsResidualHighScannerRisk: true,
    cannotAuthorizeDeployment: true,
    reusableForOtherPrs: false
  })
  assert.deepEqual(record.previousGraph, {
    manifest: '2ed2fb8337d5c93bcb524ace36b5c2a06437fe54',
    lockfile: 'f6c909b2240df9cb25a10916dc4778d86ab4afe3'
  })
  assert.deepEqual(record.approvedGraph, FROZEN_GIT_BLOBS)
  assert.deepEqual(record.dependencyDelta, {
    path: 'node_modules/terser',
    from: '5.51.2',
    to: '5.51.4',
    changedFields: ['integrity', 'resolved', 'version'],
    integrity: 'sha512-VPi1CkDvCWLGUVIToctNBG+NdHbSXwOPjHJnQ3pdB0XknaldnI76wSkAFOGxV2ZdkzOP5d6gpQ5c58XvDghRvw=='
  })
  assert.deepEqual(record.permittedPackage, OFFICIAL)
  assert.deepEqual(record.prohibitions, {
    dynamicOrUntrustedGlobPatterns: true,
    dependencyAliasOrUnreviewedFork: true,
    auditIgnoreOrSeverityReduction: true,
    frontendArtifactPublication: true,
    physicalPreprodDeployment: true,
    productionOrPilotAdmission: true
  })
  assert.equal(record.finalHeadAcceptance, 'REQUIRED_BEFORE_MERGE')
}

test('C59-B01/B03/B06: PR225 exact graph and separate scoped Owner exception', () => {
  verifyGraphApproval(graphApproval)
  assert.ok(graphDecision.includes(GRAPH_DECISION))
  assert.ok(graphDecision.includes(FROZEN_GIT_BLOBS.lockfile))
  assert.match(graphDecision, /PR #225/)
  assert.match(graphDecision, /NOT_OBTAINED/)
  assert.match(graphDecision, /NOT_PATCHED/)
  assert.match(graphDecision, /NO_GO/)
  assert.equal(lock.packages['node_modules/terser']?.version, '5.51.4')
  assert.equal(lock.packages['node_modules/terser']?.integrity, graphApproval.dependencyDelta.integrity)
  assert.equal(lock.packages['node_modules/terser']?.dev, true)
  verifyFrozenDependencyGraph(pkgSource, lockSource)
})

test('C59-B01/B03/B06: missing, different or widened PR225 approval DENIED', () => {
  assert.throws(() => verifyGraphApproval(undefined))
  assert.throws(() => verifyGraphApproval(graphApproval, Date.parse(EXPIRY_UTC)))
  assert.throws(() => verifyGraphApproval(graphApproval, NaN))
  const mutate = fn => {
    const candidate = structuredClone(graphApproval)
    fn(candidate)
    assert.throws(() => verifyGraphApproval(candidate, Date.parse('2026-12-02T00:00:00Z')))
  }
  mutate(p => { p.prNumber = 226 })
  mutate(p => { p.decisionId = SOLO_DECISION })
  mutate(p => { p.approvedGraph.lockfile = p.previousGraph.lockfile })
  mutate(p => { p.approvedGraph.manifest = 'UNREVIEWED' })
  mutate(p => { p.dependencyDelta.to = '5.51.5' })
  mutate(p => { p.permittedPackage.version = '4.0.8' })
  mutate(p => { p.expiresAtUtc = '2026-12-20T00:00:00Z' })
  mutate(p => { p.scope = 'PRODUCTION' })
  mutate(p => { p.softwareState = 'PATCH_VERIFIED' })
  mutate(p => { p.reviewSeparationException.reusableForOtherPrs = true })
  mutate(p => { p.reviewSeparationException.scope = 'ALL_PRS' })
  mutate(p => { p.reviewSeparationException.independentApprovalRecorded = true })
  mutate(p => { p.reviewSeparationException.cannotAuthorizeDeployment = false })
  mutate(p => { p.prohibitions.auditIgnoreOrSeverityReduction = false })
  mutate(p => { p.finalHeadAcceptance = 'WAIVED' })
  mutate(p => { delete p.reviewSeparationException })
})

function verifyConditionalPolicy(record, nowMs = Date.now()) {
  assert.equal(record.schema, 'ISSUE59_WITHDRAWN_ADVISORY_RISK_V1')
  assert.equal(record.decisionId, DECISION)
  assert.equal(record.ownerDecision, 'CONDITIONAL_SCOPED_RECLASSIFICATION')
  assert.equal(record.advisoryId, 'GHSA-fc5q-39xc-vjpf')
  assert.equal(record.cveId, 'CVE-2026-112366')
  assert.equal(record.advisoryState, 'WITHDRAWN_2026-11-18')
  assert.equal(record.softwareState, 'UNPATCHED_NO_PATCH_CLAIM')
  assert.equal(record.scope, 'APP00A_SYNTHETIC_CI_BUILD_TOOLS_ONLY')
  assert.equal(record.expiresAtUtc, EXPIRY_UTC, 'No automatic expiry extension')
  assert.ok(Number.isFinite(nowMs))
  assert.ok(nowMs < Date.parse(EXPIRY_UTC),
    'Issue #59 risk acceptance EXPIRED: explicit new Owner decision and security reassessment required')
  assert.deepEqual(record.permittedPackage, OFFICIAL)
  assert.deepEqual(record.requiredApprovals, {
    owner: 'CONDITIONAL_DIRECTION_APPROVED_2026-11-19',
    independentSecurityReview: 'NOT_OBTAINED_SOLO_OWNER_EXCEPTION_PR61_ONLY',
    soloOwnerSecurityRiskAcceptance: 'EXPLICIT_APPROVED_2026-11-19',
    finalHeadAcceptance: 'REQUIRED_BEFORE_MERGE'
  })
  assert.deepEqual(record.reviewSeparationException, {
    decisionId: SOLO_DECISION,
    gate: 'C59-B06',
    scope: 'PR61_ISSUE59_SOURCE_ONLY',
    reviewType: 'SOLO_OWNER_RISK_ACCEPTANCE_NOT_INDEPENDENT_SECURITY_REVIEW',
    independentApprovalRecorded: false,
    ownerAcceptsResidualHighScannerRisk: true,
    cannotAuthorizeDeployment: true
  })
  assert.deepEqual(record.prohibitions, {
    dynamicOrUntrustedGlobPatterns: true,
    dependencyAliasOrUnreviewedFork: true,
    auditIgnoreOrSeverityReduction: true,
    frontendArtifactPublication: true,
    physicalPreprodDeployment: true,
    productionOrPilotAdmission: true
  })
}

function verifyPinnedDevelopmentDependency(data) {
  assert.equal(data.lockfileVersion, 3)
  assert.ok(data.packages && typeof data.packages === 'object')
  const paths = Object.entries(data.packages)
    .filter(([path]) => path === 'node_modules/picomatch' || path.endsWith('/node_modules/picomatch'))
  assert.equal(paths.length, 1, 'Unreviewed extra/removed picomatch resolution')
  const [path, entry] = paths[0]
  assert.equal(path, OFFICIAL.path)
  assert.equal(entry.version, OFFICIAL.version, 'New picomatch version needs a new security decision')
  assert.equal(entry.resolved, OFFICIAL.resolved, 'Not the approved official npm tarball')
  assert.equal(entry.integrity, OFFICIAL.integrity, 'Package bytes/integrity changed')
  assert.equal(entry.dev, true, 'Build-only dependency was promoted to production')

  for (const [location, item] of Object.entries(data.packages)) {
    assert.doesNotMatch(location, /node_modules\/(?:@rootio|@ryotsu)\/picomatch(?:\/|$)/,
      'Unreviewed fork or alias')
    if (location.endsWith('/node_modules/workbox-build') || location === 'node_modules/workbox-build') {
      assert.equal(item.dev, true, 'Workbox must remain build-time-only')
    }
  }
  const root = data.packages['']
  assert.ok(root)
  assert.equal(root.dependencies?.picomatch, undefined)
  assert.equal(root.devDependencies?.picomatch, undefined)
  assert.equal(root.engines?.node, '>=26.13.1 <27')
  assert.equal(root.devDependencies?.vite, '8.3.8')
  assert.equal(root.devDependencies?.['vite-plugin-pwa'], '2.0.0')
}

test('C59-B01/B03: exact Owner decision, unchanged unpatched classification and review expiry', () => {
  verifyConditionalPolicy(policy)
  assert.match(decision, /OWN-ISSUE59-B-20261119/)
  assert.match(decision, /C59-B06/)
  assert.match(decision, /NO_GO/)
  assert.match(soloOwnerDecision, /OWN-ISSUE59-SOLO-OWNER-20261119/)
  assert.match(soloOwnerDecision, /NOT[ _]OBTAINED|NOT[ _]MET/)
  assert.match(soloOwnerDecision, /NOT_PATCHED/)
  assert.match(soloOwnerDecision, /NO.*PREPROD|PREPROD.*NOT_VERIFIED|do not deploy physical PREPROD/)
})

test('C59-B01: only the official picomatch 4.0.7 dev-only exact npm tarball is admitted', () => {
  verifyPinnedDevelopmentDependency(lock)
  assert.equal(pkg.dependencies?.picomatch, undefined)
  assert.equal(pkg.devDependencies?.picomatch, undefined)
  assert.equal(pkg.engines?.node, '>=26.13.1 <27')
  assert.equal(pkg.devDependencies?.vite, '8.3.8')
  assert.equal(pkg.devDependencies?.['vite-plugin-pwa'], '2.0.0')
  assert.deepEqual(pkg.overrides, { 'workbox-build': { glob: '14.0.6' } },
    'Unexpected nested/global dependency override needs a new review')
  assert.deepEqual(Object.keys(pkg.dependencies || {}).sort(), ['react', 'react-dom'])
  assert.equal(pkg.dependencies.react, '19.3.1')
  assert.equal(pkg.dependencies['react-dom'], '19.3.1')
  assert.equal(pkg.scripts?.build, 'tsc -b && vite build',
    'Build script must not accept uncontrolled glob inputs')
  const [major, minor, patch] = process.versions.node.split('.').map(Number)
  assert.equal(major, 26, 'Risk verification requires Node.js 26 LTS')
  assert.ok(minor > 13 || (minor === 13 && patch >= 1),
    'Risk verification requires Node 26.13.1+')
})

test('C59-B01 negative cases: version, second resolution, production flag, publisher or integrity drift DENIED', () => {
  const mutate = fn => {
    const candidate = structuredClone(lock)
    fn(candidate)
    assert.throws(() => verifyPinnedDevelopmentDependency(candidate))
  }
  mutate(l => { l.packages['node_modules/picomatch'].version = '4.0.6' })
  mutate(l => { l.packages['node_modules/picomatch'].version = '4.0.8' })
  mutate(l => { l.packages['node_modules/picomatch'].dev = false })
  mutate(l => { l.packages['node_modules/picomatch'].resolved = 'https://example.invalid/picomatch.tgz' })
  mutate(l => { l.packages['node_modules/picomatch'].integrity = 'sha512-UNREVIEWED' })
  mutate(l => { l.packages['node_modules/extra/node_modules/picomatch'] = structuredClone(l.packages['node_modules/picomatch']) })
  mutate(l => { l.packages['node_modules/@ryotsu/picomatch'] = { version: '4.0.7-a', dev: true } })
  mutate(l => { l.packages['node_modules/workbox-build'].dev = false })
  mutate(l => { l.packages[''].dependencies.picomatch = '4.0.7' })
})

test('C59-B03 negative cases: expired, extended, widened or missing risk decision DENIED', () => {
  assert.throws(() => verifyConditionalPolicy(policy, Date.parse(EXPIRY_UTC)))
  const mutate = fn => {
    const candidate = structuredClone(policy)
    fn(candidate)
    assert.throws(() => verifyConditionalPolicy(candidate, Date.parse('2026-11-19T00:00:00Z')))
  }
  mutate(p => { p.expiresAtUtc = '2027-12-19T00:00:00Z' })
  mutate(p => { p.scope = 'PRODUCTION' })
  mutate(p => { p.decisionId = 'SELF_APPROVED' })
  mutate(p => { p.advisoryState = 'FIXED' })
  mutate(p => { p.softwareState = 'PATCH_VERIFIED' })
  mutate(p => { p.prohibitions.frontendArtifactPublication = false })
  mutate(p => { p.requiredApprovals.independentSecurityReview = 'WAIVED' })
  mutate(p => { p.requiredApprovals.soloOwnerSecurityRiskAcceptance = 'NOT_APPROVED' })
  mutate(p => { p.requiredApprovals.finalHeadAcceptance = 'WAIVED' })
  mutate(p => { p.reviewSeparationException.scope = 'ALL_SECURITY_PRS' })
  mutate(p => { p.reviewSeparationException.independentApprovalRecorded = true })
  mutate(p => { p.reviewSeparationException.ownerAcceptsResidualHighScannerRisk = false })
  mutate(p => { p.reviewSeparationException.decisionId = 'SELF_ATTESTED' })
  mutate(p => { p.reviewSeparationException.cannotAuthorizeDeployment = false })
  mutate(p => { delete p.reviewSeparationException })
  mutate(p => { delete p.permittedPackage })
})
