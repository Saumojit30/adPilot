import { flushPromises, mount } from '@vue/test-utils'
import { http, HttpResponse } from 'msw'
import { createPinia } from 'pinia'
import { defineComponent, h, ref } from 'vue'
import { describe, expect, it, vi } from 'vitest'
import { createMemoryHistory, createRouter } from 'vue-router'
import { useFetch } from '../composables/useFetch'
import { useAuthStore } from '../stores/auth'
import AdAccountsView from '../views/AdAccountsView.vue'
import CampaignDetailView from '../views/CampaignDetailView.vue'
import CampaignsView from '../views/CampaignsView.vue'
import DashboardView from '../views/DashboardView.vue'
import { analyticsHandlers, campaignsFixture, overviewFixture } from './analytics-fixtures'
import { server } from './msw'

// ECharts needs a real canvas; client-logic tests mock the renderer
// (real chart rendering is Playwright/CI territory, labelled as such).
vi.mock('echarts/core', () => ({
  use: () => undefined,
  init: () => ({ setOption: () => undefined, resize: () => undefined, dispose: () => undefined }),
}))
vi.mock('echarts/charts', () => ({ LineChart: {} }))
vi.mock('echarts/components', () => ({
  GridComponent: {},
  LegendComponent: {},
  TooltipComponent: {},
}))
vi.mock('echarts/renderers', () => ({ CanvasRenderer: {} }))

async function mountView(
  component: Parameters<typeof mount>[0],
  path: string,
  permissions = ['analytics.read', 'adaccounts.read', 'adaccounts.write', 'adaccounts.sync'],
  overrides: Parameters<typeof server.use> = [],
) {
  server.use(...overrides, ...analyticsHandlers)
  const pinia = createPinia()
  const router = createRouter({
    history: createMemoryHistory(),
    routes: [
      { path: '/dashboard', component: DashboardView },
      { path: '/campaigns', component: CampaignsView },
      { path: '/campaigns/:id', component: CampaignDetailView },
      { path: '/ad-accounts', component: AdAccountsView },
    ],
  })
  await router.push(path)
  const wrapper = mount(component, { global: { plugins: [pinia, router] } })
  const auth = useAuthStore(pinia)
  auth.initClientHooks(() => undefined)
  auth.accessToken = 'access-for-org-a'
  auth.permissions = permissions
  auth.activeOrganization = { id: 'org-a', name: 'Org A', role: 'Owner' }
  return { wrapper, router, auth }
}

describe('dashboard overview (US-4)', () => {
  it('renders KPI golden values with change semantics', async () => {
    const { wrapper } = await mountView(DashboardView, '/dashboard?from=2026-12-01&to=2026-12-07')
    await vi.waitFor(() => expect(wrapper.text()).toContain('INR 412,350.00'))
    expect(wrapper.text()).toContain('1,284')
    expect(wrapper.text()).toContain('3.42×')
    expect(wrapper.text()).toContain('INR 321.14')
    expect(wrapper.text()).toContain('▲ +8.49%')
    // Spend up is neutral; CPA up is negative; ROAS down is negative.
    const badges = wrapper.findAll('.badge')
    expect(badges[0]?.classes()).toContain('neutral')
    expect(badges[3]?.classes()).toContain('negative')
    // Channel table from the same payload.
    expect(wrapper.text()).toContain('Google')
    expect(wrapper.text()).toContain('INR 220,000.00')
    expect(wrapper.text()).not.toContain('Data may be stale')
  })

  it('shows stale banner when isStale', async () => {
    const { wrapper } = await mountView(DashboardView, '/dashboard', undefined, [
      http.get('/api/v1/analytics/overview', () =>
        HttpResponse.json({ ...overviewFixture, isStale: true }),
      ),
    ])
    await vi.waitFor(() => expect(wrapper.text()).toContain('Data may be stale'))
  })

  it('empty state with CTA when no accounts connected', async () => {
    const { wrapper } = await mountView(DashboardView, '/dashboard', undefined, [
      http.get('/api/v1/analytics/overview', () =>
        HttpResponse.json({ ...overviewFixture, byChannel: [], lastSyncUtc: null }),
      ),
    ])
    await vi.waitFor(() => expect(wrapper.text()).toContain('No ad accounts connected'))
    expect(wrapper.find('a[href="/ad-accounts"]').exists()).toBe(true)
  })

  it('sends explicit from/to from URL state', async () => {
    const seen: string[] = []
    const { wrapper } = await mountView(
      DashboardView,
      '/dashboard?from=2026-12-01&to=2026-12-07',
      undefined,
      [
        http.get('/api/v1/analytics/overview', ({ request }) => {
          seen.push(new URL(request.url).search)
          return HttpResponse.json(overviewFixture)
        }),
      ],
    )
    await vi.waitFor(() => expect(wrapper.text()).toContain('INR 412,350.00'))
    expect(seen.some((s) => s.includes('from=2026-12-01') && s.includes('to=2026-12-07'))).toBe(
      true,
    )
  })
})

describe('campaigns table (US-5)', () => {
  it('renders rows with null CPA as em dash, server sort params', async () => {
    const seen: string[] = []
    const { wrapper } = await mountView(
      CampaignsView,
      '/campaigns?from=2026-12-01&to=2026-12-07&channel=meta&sort=-cpa',
      undefined,
      [
        http.get('/api/v1/analytics/campaigns', ({ request }) => {
          seen.push(new URL(request.url).search)
          return HttpResponse.json(campaignsFixture)
        }),
      ],
    )
    await vi.waitFor(() => expect(wrapper.text()).toContain('Brand Search'))
    expect(wrapper.text()).toContain('Prospecting')
    expect(wrapper.text()).toContain('—')
    expect(seen.some((s) => s.includes('channel=meta') && s.includes('sort=-cpa'))).toBe(true)
    const cpaHeader = wrapper.findAll('th').find((th) => th.text().includes('CPA'))
    expect(cpaHeader?.attributes('aria-sort')).toBe('descending')
  })

  it('detail renders daily table with no-data row; unknown id identical 404', async () => {
    const { wrapper } = await mountView(
      CampaignDetailView,
      '/campaigns/camp-1?from=2026-12-01&to=2026-12-07',
    )
    await vi.waitFor(() => expect(wrapper.text()).toContain('Brand Search'))
    expect(wrapper.text()).toContain('No data')
    expect(wrapper.text()).toContain('INR 100.00')

    const { wrapper: missing } = await mountView(CampaignDetailView, '/campaigns/nope')
    await vi.waitFor(() => expect(missing.text()).toContain('Campaign not found'))
  })
})

describe('ad accounts page (decision 5)', () => {
  it('lists health and gates connect/sync affordances by permission', async () => {
    const { wrapper } = await mountView(AdAccountsView, '/ad-accounts')
    await vi.waitFor(() => expect(wrapper.text()).toContain('Org A Google'))
    expect(wrapper.text()).toContain('Sync now')
    expect(wrapper.text()).toContain('Connect account')

    const { wrapper: viewer } = await mountView(AdAccountsView, '/ad-accounts', [
      'analytics.read',
      'adaccounts.read',
    ])
    await vi.waitFor(() => expect(viewer.text()).toContain('Org A Google'))
    expect(viewer.text()).not.toContain('Sync now')
    expect(viewer.text()).toContain('requires an Admin')
  })
})

describe('useFetch race/abort guard (design §8)', () => {
  // One harness component definition for both tests
  // (vue/one-component-per-file); path supplied per mount.
  function harness(path: () => string) {
    return defineComponent({
      setup() {
        const state = useFetch<{ v: string }>(path)
        return () => h('div', state.data.value?.v ?? 'none')
      },
    })
  }

  it('out-of-order response never overwrites newer state', async () => {
    server.use(
      http.get('/api/v1/probe', async ({ request }) => {
        const v = new URL(request.url).searchParams.get('v')
        if (v === '1') await new Promise((r) => setTimeout(r, 60))
        return HttpResponse.json({ v })
      }),
    )
    const pinia = createPinia()
    const path = ref('/probe?v=1')
    const wrapper = mount(harness(() => path.value), { global: { plugins: [pinia] } })
    useAuthStore(pinia).initClientHooks(() => undefined)
    path.value = '/probe?v=2'
    await flushPromises()
    await vi.waitFor(() => expect(wrapper.text()).toBe('2'))
    await new Promise((r) => setTimeout(r, 90))
    await flushPromises()
    expect(wrapper.text()).toBe('2')
  })

  // Regression (CI 50802383947): the deduped shared promise carried
  // the first caller's AbortSignal, so the first instance unmounting
  // (dashboard remount / org-epoch) aborted the request for the
  // second instance too — data stayed null, AbortError suppressed.
  it('first instance unmounting does not abort the shared request for the second', async () => {
    let calls = 0
    server.use(
      http.get('/api/v1/probe-shared', async () => {
        calls++
        await new Promise((r) => setTimeout(r, 60))
        return HttpResponse.json({ v: 'shared' })
      }),
    )
    const pinia = createPinia()
    const Harness = harness(() => '/probe-shared')
    const first = mount(Harness, { global: { plugins: [pinia] } })
    useAuthStore(pinia).initClientHooks(() => undefined)
    const second = mount(Harness, { global: { plugins: [pinia] } })
    // First instance leaves while the shared request is in flight.
    first.unmount()
    await vi.waitFor(() => expect(second.text()).toBe('shared'))
    // Dedupe preserved: one network request served both instances.
    expect(calls).toBe(1)
  })
})
