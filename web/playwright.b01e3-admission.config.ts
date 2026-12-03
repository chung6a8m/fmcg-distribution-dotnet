import { defineConfig, devices } from '@playwright/test'
import { join } from 'node:path'

const { APP02C1_WEB_URL: baseURL, APP02C1_RUN_ID: run, B01E3_PHASE: phase, B01E3_EVIDENCE_DIR: directory } = process.env
if (!baseURL || !/^http:\/\/127\.0\.0\.1:\d+$/.test(baseURL) || !run || !/^[a-f0-9]{32}$/.test(run) ||
  !phase || !['start', 'resume', 'next-day'].includes(phase) || !directory) {
  throw new Error('Start the nonce-owned B01E.3 admission verifier through Run-App03Dev.ps1.')
}
export default defineConfig({
  testDir: './e2e-b01e3-admission',
  outputDir: join(directory, phase, 'browser'),
  reporter: [['list'], ['junit', { outputFile: join(directory, phase, 'junit.xml') }]],
  workers: 1,
  retries: 0,
  timeout: 90_000,
  use: { ...devices['Desktop Chrome'], baseURL, actionTimeout: 12_000,
    serviceWorkers: 'block', trace: 'off', screenshot: 'off', video: 'off' },
})
