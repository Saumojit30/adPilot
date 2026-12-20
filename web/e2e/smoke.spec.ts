import { expect, test } from '@playwright/test'

// Backlog T8 done-criterion: "Login and switching work against the
// real API." Seeded demo user from T5 (dev-only password, README).
const SEEDED_EMAIL = 'a-owner@adpilot.local'
const SEEDED_PASSWORD = 'AdPilot!Demo2026'

test('seeded user logs in and sees the shell', async ({ page }) => {
  await page.goto('/login')
  await page.fill('#email', SEEDED_EMAIL)
  await page.fill('#password', SEEDED_PASSWORD)
  await page.click('button[type=submit]')
  await expect(page.getByText('Workspace ready')).toBeVisible()
  await expect(page.getByLabel('Organization')).toBeVisible()
  await page.getByRole('link', { name: 'Dashboard' }).click()
  await expect(page.getByText('Dashboard arrives in T9')).toBeVisible()
})

test('register, create two orgs, switch between them', async ({ page }) => {
  const email = `e2e-${Date.now()}@example.com`
  await page.goto('/register')
  await page.fill('#displayName', 'E2E User')
  await page.fill('#email', email)
  await page.fill('#password', 'Password123')
  await page.click('button[type=submit]')
  // No-org funnel -> create organization.
  await expect(page.getByRole('heading', { name: 'Create organization' })).toBeVisible()
  await page.fill('#name', 'E2E Org One')
  await page.click('button[type=submit]')
  await expect(page.getByText('Workspace ready')).toBeVisible()

  // Create a second org via the switcher, then switch back.
  await page.getByLabel('Organization').selectOption('__create__')
  await page.fill('#name', 'E2E Org Two')
  await page.click('button[type=submit]')
  await expect(page.getByRole('heading', { name: 'E2E Org Two' })).toBeVisible()

  const switcher = page.getByLabel('Organization')
  const options = await switcher.locator('option').all()
  let orgOneValue = ''
  for (const option of options) {
    if ((await option.textContent())?.includes('E2E Org One')) {
      orgOneValue = (await option.getAttribute('value')) ?? ''
    }
  }
  expect(orgOneValue).not.toBe('')
  await switcher.selectOption(orgOneValue)
  await expect(page.getByRole('heading', { name: 'E2E Org One' })).toBeVisible()
})
