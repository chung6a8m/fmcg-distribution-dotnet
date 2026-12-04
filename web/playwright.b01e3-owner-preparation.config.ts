import { defineConfig, devices } from '@playwright/test'
import { join } from 'node:path'

const { APP02C1_WEB_URL: baseURL, APP02C1_RUN_ID: run, B01E3_OWNER_PHASE: phase,
  B01E3_OWNER_DIR: directory } = process.env
if (!baseURL || !/^http:\/\/127\.0\.0\.1:\d+$/.test(baseURL) || !run || !/^[a-f0-9]{32}$/.test(run) ||
  !phase || !['start', 'resume', 'next-day'].includes(phase) || !directory) {
  throw new Error('Use the nonce-owned VerifyB01E3OwnerPreparation launcher action.')
}
export default defineConfig({
  testDir: './e2e-b01e3-owner-preparation',
  outputDir: join(directory, phase, 'browser'),
  reporter: [['list'], ['junit', { outputFile: join(directory, phase, 'junit.xml') }]],
  workers: 1, retries: 0, timeout: 150_000,
  use: { ...devices['Desktop Chrome'], baseURL, actionTimeout: 12_000,
    serviceWorkers: 'block', trace: 'off', screenshot: 'off', video: 'off' },
})
