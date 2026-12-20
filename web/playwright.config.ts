import { defineConfig } from '@playwright/test'

// E2E smoke against the real compose stack (T8 decision 4). CI runs
// this after compose up with the demo seed enabled; locally it needs
// the stack on PLAYWRIGHT_BASE_URL (default the compose web port).
export default defineConfig({
  testDir: './e2e',
  timeout: 60_000,
  retries: process.env.CI ? 1 : 0,
  use: {
    baseURL: process.env.PLAYWRIGHT_BASE_URL ?? 'http://localhost:8080',
    trace: 'retain-on-failure',
  },
  projects: [{ name: 'chromium', use: { browserName: 'chromium' } }],
})
