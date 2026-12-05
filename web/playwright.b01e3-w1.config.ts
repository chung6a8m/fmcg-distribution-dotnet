import { defineConfig } from '@playwright/test'
import { join } from 'node:path'

const { APP02C1_WEB_URL: baseURL, APP02C1_RUN_ID: run, B01W1_DIR: directory,
  B01W1_PHASE: phase, B01W1_TENANT: tenant } = process.env
if (!baseURL || !/^http:\/\/(localhost|127\.0\.0\.1):\d+$/.test(baseURL) ||
    !run || !/^[a-f0-9]{32}$/.test(run) || !directory ||
    !['bind', 'resume'].includes(phase ?? '') ||
    !['tenant-a', 'tenant-b'].includes(tenant ?? ''))
  throw new Error('W1 is restricted to the owned APP-03 session')
export default defineConfig({
  testDir: './e2e-b01e3-w1', workers: 1, retries: 0, timeout: 120_000,
  outputDir: join(directory, phase + '-' + tenant, 'output'),
  reporter: [['line'], ['junit', { outputFile: join(directory, phase + '-' + tenant, 'junit.xml') }]],
  use: { baseURL, browserName: 'chromium', actionTimeout: 12_000, serviceWorkers: 'block',
    screenshot: 'off', video: 'off', trace: 'off' },
})
