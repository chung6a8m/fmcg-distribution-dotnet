import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import { test } from 'node:test'

const pkg = JSON.parse(readFileSync(new URL('../package.json', import.meta.url), 'utf8'))
const lock = JSON.parse(readFileSync(new URL('../package-lock.json', import.meta.url), 'utf8'))

function isPatchedGlob(version) {
  const match = /^(\d+)\.(\d+)\.(\d+)$/.exec(version)
  if (!match) return false
  const [, major, minor, patch] = match.map(Number)
  return major > 14 || (major === 14 && (minor > 0 || patch >= 2))
}

test('Workbox lockfile resolves the patched glob major (GHSA-3g3m-2fjr-6pw4)', () => {
  const pinnedGlob = pkg.overrides?.['workbox-build']?.glob
  assert.ok(pinnedGlob && isPatchedGlob(pinnedGlob), 'Workbox needs a patched glob override until upstream ships one')

  const installed = Object.entries(lock.packages).filter(([path]) => path.endsWith('node_modules/glob'))
  assert.ok(installed.length > 0, 'glob should be present as the Workbox build dependency')
  for (const [path, entry] of installed) {
    assert.ok(isPatchedGlob(entry.version), `Vulnerable glob resolution: ${path}@${entry.version}`)
    assert.equal(entry.version, pinnedGlob, `Unexpected glob resolution: ${path}`)
  }
})

test('Workbox and patched glob stay build-time-only dependencies', () => {
  assert.ok(pkg.devDependencies['vite-plugin-pwa'])
  assert.equal(pkg.dependencies['vite-plugin-pwa'], undefined)
  assert.equal(lock.packages['node_modules/workbox-build']?.dev, true)
  assert.equal(lock.packages['node_modules/glob']?.dev, true)
})

test('Node.js 26 LTS runtime and lockfile engine stay aligned', () => {
  assert.equal(pkg.engines.node, '>=26.13.1 <27')
  assert.equal(lock.packages['']?.engines?.node, pkg.engines.node)
  const [major, minor, patch] = process.versions.node.split('.').map(Number)
  assert.equal(major, 26, 'Use Node.js 26 LTS to test frontend dependencies')
  assert.ok(
    minor > 13 || (minor === 13 && patch >= 1),
    `Node.js 26.13.1+ security baseline is required; found ${process.versions.node}`
  )
})

test('Terser lockfile resolves patched build-only versions (GHSA-6jpm-p5cq-9q44)', () => {
  const installed = Object.entries(lock.packages).filter(([path]) => path.endsWith('node_modules/terser'))
  assert.ok(installed.length > 0, 'Expected the existing build-time Terser dependency')
  for (const [path, entry] of installed) {
    const match = /^(\d+)\.(\d+)\.(\d+)$/.exec(entry.version)
    assert.ok(match, `Expected a stable Terser version: ${path}@${entry.version}`)
    const [, major, minor, patch] = match.map(Number)
    assert.ok(major > 5 || (major === 5 && (minor > 51 || (minor === 51 && patch >= 3)))
      || (major === 4 && (minor > 8 || (minor === 8 && patch >= 2))),
      `Unpatched Terser: ${path}@${entry.version}`)
    assert.equal(entry.dev, true, `Terser must remain build-time only: ${path}`)
  }
})

test('Terser input sourcemap respects explicit sourcesContent opt-out (GHSA-6jpm-p5cq-9q44)', async () => {
  const { minify } = await import('terser')
  const original = '// synthetic source marker\nconsole.log(42);'
  const content = JSON.stringify({
    version: 3, file: 'input.js', sources: ['original.js'], names: [],
    mappings: 'AACA', sourcesContent: [original],
  })
  for (const includeSources of [false, true]) {
    const result = await minify({ 'input.js': 'console.log(42);' }, {
      compress: false, mangle: false,
      sourceMap: { content, filename: 'output.js', includeSources },
    })
    const map = JSON.parse(result.map)
    assert.equal(map.file, 'output.js')
    assert.ok(map.sources.includes('original.js'), 'Input sourcemap must actually be consumed')
    if (includeSources) {
      assert.equal(map.sourcesContent[map.sources.indexOf('original.js')], original)
    } else {
      assert.equal(map.sourcesContent, undefined)
    }
  }
})
