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
  await page
    .getByRole('navigation', { name: 'Primary' })
    .getByRole('link', { name: 'Dashboard', exact: true })
    .click()
  await expect(page.getByRole('heading', { name: 'Dashboard', exact: true })).toBeVisible()
})

test('register, create two orgs, switch between them', async ({ page }) => {
  const email = `e2e-${Date.now()}@example.com`
  await page.goto('/register')
  await page.fill('#displayName', 'E2E User')
  await page.fill('#email', email)
  await page.fill('#password', 'Password123')
  await page.click('button[type=submit]')
  // No-org funnel -> create organization.
  await expect(page.getByRole('heading', { name: 'Create organization', exact: true })).toBeVisible()
  await page.fill('#name', 'E2E Org One')
  await page.click('button[type=submit]')
  await expect(page.getByText('Workspace ready')).toBeVisible()

  // Create a second org via the switcher, then switch back.
  await page.getByLabel('Organization').selectOption('__create__')
  await page.fill('#name', 'E2E Org Two')
  await page.click('button[type=submit]')
  await expect(page.getByRole('heading', { name: 'E2E Org Two', exact: true })).toBeVisible()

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
  await expect(page.getByRole('heading', { name: 'E2E Org One', exact: true })).toBeVisible()
})

// T9 (US-4/US-5): seeded login -> dashboard KPIs -> campaigns ->
// drill-down daily table, against the real compose stack. Seeded
// metrics materialize via the Worker sync (T6), which may still be
// running when the stack first answers — poll the dashboard until
// spend is non-zero rather than assuming sync has finished.
test('seeded dashboard KPIs and campaign drill-down', async ({ page }) => {
  test.setTimeout(180_000)
  await page.goto('/login')
  await page.fill('#email', SEEDED_EMAIL)
  await page.fill('#password', SEEDED_PASSWORD)
  await page.click('button[type=submit]')
  await expect(page.getByText('Workspace ready')).toBeVisible()

  await page
    .getByRole('navigation', { name: 'Primary' })
    .getByRole('link', { name: 'Dashboard', exact: true })
    .click()
  await expect(page.getByRole('heading', { name: 'Dashboard', exact: true })).toBeVisible()
  const spendCard = page.locator('.kpi', { hasText: 'Spend' })
  await expect
    .poll(
      async () => {
        // Let the dashboard data load settle before reloading:
        // reloading mid-flight aborts analytics requests in the
        // browser (CI 50805278599, nginx 499s). Server compute is
        // decoupled from disconnect, but the test should still
        // observe a settled page, not race its own reloads.
        await page
          .waitForLoadState('networkidle', { timeout: 10_000 })
          .catch(() => undefined)
        const text = (await spendCard.textContent()) ?? ''
        if (!text.includes('0.00')) return text
        await page.reload()
        await page
          .waitForLoadState('networkidle', { timeout: 10_000 })
          .catch(() => undefined)
        return (await spendCard.textContent()) ?? ''
      },
      { timeout: 120_000, intervals: [5_000] },
    )
    .not.toContain('0.00')
  await expect(page.locator('.kpi', { hasText: 'ROAS' })).toBeVisible()
  await expect(page.getByRole('heading', { name: 'Channels', exact: true })).toBeVisible()

  await page
    .getByRole('navigation', { name: 'Primary' })
    .getByRole('link', { name: 'Campaigns', exact: true })
    .click()
  await expect(page.getByRole('heading', { name: 'Campaigns', exact: true })).toBeVisible()
  const firstCampaign = page.locator('tbody tr th a').first()
  await expect(firstCampaign).toBeVisible()
  await firstCampaign.click()
  await expect(page.getByRole('heading', { name: 'Daily metrics', exact: true })).toBeVisible()
  await expect(page.locator('tbody tr').first()).toBeVisible()
})

// T11 (FR-5.2/5.3): seeded Org A alerts visible after sync ->
// acknowledge -> row exits the Open filter and badge decrements.
// Alerts materialize via Worker sync + post-sync evaluation, so poll
// with reload like the KPI smoke; never assert absence early. The
// ack mutates seeded state, so a retry may find one alert already
// acknowledged — assertions are relative to the count first seen.
test('seeded alerts visible and acknowledge flow', async ({ page }) => {
  test.setTimeout(180_000)
  await page.goto('/login')
  await page.fill('#email', SEEDED_EMAIL)
  await page.fill('#password', SEEDED_PASSWORD)
  await page.click('button[type=submit]')
  await expect(page.getByText('Workspace ready')).toBeVisible()

  await page
    .getByRole('navigation', { name: 'Primary' })
    .getByRole('link', { name: /Alerts/ })
    .click()
  await expect(page.getByRole('heading', { name: 'Alerts', exact: true })).toBeVisible()

  const rows = page.locator('tbody tr')
  await expect
    .poll(
      async () => {
        // Count only a settled page: reloading then counting
        // immediately reads 0 before Vue fetches/renders, and
        // every poll iteration repeated that race (CI
        // 51224370437: API returned 2 alerts, 919 bytes, rows
        // stayed 0 for 120s). Same settle discipline as KPI poll.
        await page
          .waitForLoadState('networkidle', { timeout: 10_000 })
          .catch(() => undefined)
        const count = await rows.count()
        if (count > 0) return count
        await page.reload()
        await page
          .waitForLoadState('networkidle', { timeout: 10_000 })
          .catch(() => undefined)
        return rows.count()
      },
      { timeout: 120_000, intervals: [5_000] },
    )
    .toBeGreaterThan(0)
  // Org A seeded alerts: Google Brand Search spend + Meta Prospecting
  // CTR, both High (the third seeded alert is Org B's).
  await expect(page.locator('tbody')).toContainText('High')

  const before = await rows.count()
  const badge = page.locator('.nav-badge')
  const badgeBefore = (await badge.count()) > 0 ? Number(await badge.textContent()) : 0

  await rows
    .first()
    .getByRole('button', { name: /^Acknowledge/ })
    .click()
  await expect(page.getByText(/Alert acknowledged/)).toBeVisible()
  await expect(rows).toHaveCount(before - 1)
  if (badgeBefore > 1) {
    await expect(badge).toHaveText(String(badgeBefore - 1))
  } else {
    await expect(badge).toHaveCount(0)
  }
})

// T14 (FR-6.3–6.5, US-7): seeded login -> Reports -> generate ->
// detail polls to Completed with citations visible. Generation is
// async (Worker claim + ai-service fake LLM + MCP tools), so poll
// the detail status; never assert Completed immediately.
test('seeded report generation completes with citations', async ({ page }) => {
  test.setTimeout(240_000)
  await page.goto('/login')
  await page.fill('#email', SEEDED_EMAIL)
  await page.fill('#password', SEEDED_PASSWORD)
  await page.click('button[type=submit]')
  await expect(page.getByText('Workspace ready')).toBeVisible()

  await page
    .getByRole('navigation', { name: 'Primary' })
    .getByRole('link', { name: 'Reports', exact: true })
    .click()
  await expect(page.getByRole('heading', { name: 'Reports', exact: true })).toBeVisible()

  await page.fill('#report-prompt', 'Summarize ad performance for the period.')
  await page.getByRole('button', { name: 'Generate report' }).click()

  // Detail page: status chip reaches Completed, citations render.
  await expect(page.getByRole('heading', { name: 'Report', exact: true })).toBeVisible()
  await expect
    .poll(
      async () => {
        const chip = page.locator('.status-chip').first()
        return (await chip.textContent())?.trim() ?? ''
      },
      { timeout: 180_000, intervals: [5_000] },
    )
    .toBe('Completed')
  await expect(page.locator('.report-content')).toContainText('[tc:')
  await expect(page.getByRole('heading', { name: 'Citations', exact: true })).toBeVisible()
  await expect(page.getByRole('button', { name: 'Export .md' })).toBeVisible()
})

// T16: seeded login -> Budget simulator -> sliders render with
// confidence badges -> Apply optimal split -> projected revenue
// and warnings visible. Baseline needs the Worker sync to have
// materialized seeded metrics, so poll for the optimal button.
test('seeded budget simulator optimal split', async ({ page }) => {
  test.setTimeout(240_000)
  await page.goto('/login')
  await page.fill('#email', SEEDED_EMAIL)
  await page.fill('#password', SEEDED_PASSWORD)
  await page.click('button[type=submit]')
  await expect(page.getByText('Workspace ready')).toBeVisible()

  await page
    .getByRole('navigation', { name: 'Primary' })
    .getByRole('link', { name: 'Budget simulator', exact: true })
    .click()
  await expect(
    page.getByRole('heading', { name: 'Budget simulator', exact: true }),
  ).toBeVisible()

  const optimal = page.getByTestId('apply-optimal')
  await expect
    .poll(
      async () => {
        if (await optimal.isVisible().catch(() => false)) return 'ready'
        await page.reload()
        return 'waiting'
      },
      { timeout: 180_000, intervals: [10_000] },
    )
    .toBe('ready')

  await expect(page.getByTestId('slider-google')).toBeVisible()
  await expect(page.getByTestId('slider-meta')).toBeVisible()
  await expect(page.getByText(/confidence/).first()).toBeVisible()

  await optimal.click()
  await expect(page.getByText('Projected daily revenue')).toBeVisible()
  await expect
    .poll(
      async () =>
        (await page.locator('.kpi .value').nth(1).textContent())?.trim() ??
        '',
      { timeout: 30_000, intervals: [1_000] },
    )
    .not.toBe('—')
  // Warnings/confidence always accompany a projection.
  await expect(page.getByText(/diminishing returns|confidence/).first()).toBeVisible()
})
