import base from './playwright.app02c5.config'

const artifacts = `../TestResults/app03-2/${process.env.APP02C1_RUN_ID}/sales-readiness-browser`
export default {
  ...base,
  testDir: './e2e-app03-sales-readiness',
  outputDir: `${artifacts}/browser`,
  reporter: [['list'], ['junit', { outputFile: `${artifacts}/junit.xml` }]],
  use: { ...base.use, serviceWorkers: 'block' as const },
}
