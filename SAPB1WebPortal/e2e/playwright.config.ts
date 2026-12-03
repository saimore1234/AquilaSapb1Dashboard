import { defineConfig } from '@playwright/test';

// The tests drive the real screens in a real browser (the Microsoft Edge that is installed on the machine, so no browser is downloaded).
// They talk to the demo host in demo mode: made-up SAP data and temporary tables, never a SAP connection. Start it with run-e2e.ps1.
export default defineConfig({
  testDir: './tests',
  timeout: 90_000,
  expect: { timeout: 10_000 },
  workers: 1,              // one made-up company is shared, so the tests run one after another
  fullyParallel: false,
  reporter: [['list']],
  use: {
    baseURL: process.env.E2E_URL ?? 'http://127.0.0.1:5098',
    channel: 'msedge',
    headless: true,
    screenshot: 'only-on-failure',
    trace: 'retain-on-failure'
  }
});
