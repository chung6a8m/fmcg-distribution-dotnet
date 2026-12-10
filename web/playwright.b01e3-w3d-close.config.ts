import { defineConfig } from '@playwright/test'
import { join } from 'node:path'
const { APP02C1_WEB_URL: baseURL, APP02C1_RUN_ID: run, B01W3D_CLOSE_DIR: directory } = process.env
if (!baseURL || !/^http:\/\/(localhost|127\.0\.0\.1):\d+$/.test(baseURL) ||
    !run || !/^[a-f0-9]{32}$/.test(run) || !directory)
  throw new Error('W3D close requires its owned DEV session')
export default defineConfig({
  testDir: './e2e-b01e3-w3d-close', workers: 1, retries: 0, timeout: 150_000,
  outputDir: join(directory, 'output'),
  reporter: [['line'], ['junit', { outputFile: join(directory, 'junit.xml') }]],
  use: { baseURL, browserName: 'chromium', actionTimeout: 12_000, serviceWorkers: 'block',
    screenshot: 'off', video: 'off', trace: 'off' },
})
