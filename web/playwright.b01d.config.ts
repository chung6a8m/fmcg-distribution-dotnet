import { defineConfig, devices } from '@playwright/test'

const baseURL = process.env.B01D_WEB_URL
const runId = process.env.B01D_RUN_ID
if (!baseURL || !/^http:\/\/127\.0\.0\.1:\d+$/.test(baseURL) || !runId || !/^[a-f0-9]{32}$/.test(runId))
  throw new Error('Requires the nonce-owned B01D verifier.')
const artifacts = 'test-results/b01d/' + runId
export default defineConfig({
  testDir: './e2e-b01d',
  outputDir: artifacts + '/browser',
  reporter: [['list'], ['junit', { outputFile: artifacts + '/junit.xml' }]],
  workers: 1,
  retries: 0,
  timeout: 90_000,
  use: { ...devices['Desktop Chrome'], baseURL, serviceWorkers: 'block', actionTimeout: 12_000,
    trace: 'off', screenshot: 'off', video: 'off' },
})
