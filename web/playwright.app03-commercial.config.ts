import base from './playwright.app02c5.config'

const artifacts = `../TestResults/app03-2/${process.env.APP02C1_RUN_ID}/commercial-browser`
export default {
  ...base,
  testDir: './e2e-app03-commercial',
  outputDir: `${artifacts}/browser`,
  reporter: [['list'], ['junit', { outputFile: `${artifacts}/junit.xml` }]],
  timeout: 180_000,
  use: { ...base.use, serviceWorkers: 'block' as const },
}
