import { defineConfig, devices } from '@playwright/test'

// Isolated route-controlled witness regression; never modifies the C.4 scenario config.
export default defineConfig({
  testDir: './e2e-c4-connect-diagnostic',
  outputDir: 'test-results-c4-connect-diagnostic/browser',
  reporter: [['list'], ['junit', { outputFile: 'test-results-c4-connect-diagnostic/junit.xml' }]],
  workers: 1, retries: 0, timeout: 30_000,
  use: { ...devices['Desktop Chrome'], trace: 'off', screenshot: 'off', video: 'off' },
})
