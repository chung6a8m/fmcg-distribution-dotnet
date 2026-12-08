import { defineConfig } from '@playwright/test'
import { join } from 'node:path'

const { APP02C1_WEB_URL: baseURL, APP02C1_RUN_ID: run,
  B01W3B_DIR: directory, B01W3B_PHASE: phase, B01W3B_TENANT: tenant } = process.env
if (!baseURL || !/^http:\/\/(localhost|127\.0\.0\.1):\d+$/.test(baseURL) ||
    !run || !/^[a-f0-9]{32}$/.test(run) || !directory ||
    !['sell', 'resume'].includes(phase ?? '') ||
    !['tenant-a', 'tenant-b'].includes(tenant ?? ''))
  throw new Error('W3B browser requires its nonce-owned DEV run')

export default defineConfig({
  testDir: './e2e-b01e3-w3b', workers: 1, retries: 0, timeout: 120_000,
  outputDir: join(directory, phase + '-' + tenant, 'output'),
  reporter: [['line'], ['junit', { outputFile: join(directory, phase + '-' + tenant, 'junit.xml') }]],
  use: { baseURL, browserName: 'chromium', actionTimeout: 12_000, serviceWorkers: 'block',
    screenshot: 'off', video: 'off', trace: 'off' },
})
