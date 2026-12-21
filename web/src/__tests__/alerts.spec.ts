import { flushPromises, mount } from '@vue/test-utils'
import { delay, http, HttpResponse } from 'msw'
import { createPinia, type Pinia } from 'pinia'
import { describe, expect, it, vi } from 'vitest'
import { createMemoryHistory, createRouter, type Router } from 'vue-router'
import type { DecimalString } from '../api/types'
import AppShell from '../components/AppShell.vue'
import {
  alertQueryFromQuery,
  availableActions,
  formatAlertValue,
  snoozeUntilIso,
} from '../lib/alerts'
import { formatRatioPercent } from '../lib/format'
import { useAlertsStore } from '../stores/alerts'
import { useAuthStore } from '../stores/auth'
import AlertsView from '../views/AlertsView.vue'
import DashboardView from '../views/DashboardView.vue'
import { analyticsHandlers } from './analytics-fixtures'
import { server } from './msw'

// ECharts needs a real canvas (dashboard summary test mounts the
// dashboard); mock the renderer like dashboard.spec.ts.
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

const spendAlert = {
  id: 'alert-spend',
  campaignId: 'camp-1',
  campaignName: 'Brand Search',
  channel: 'google',
  metric: 'spend',
  metricDate: '2026-12-10',
  observed: '12345.6700',
  expected: '4100.0000',
  score: '9.5000',
  severity: 'High',
  status: 'Open',
  explanation: 'Spend was 3.0x the 14-day median (robust score 9.5).',
  snoozedUntilUtc: null,
  resolvedBy: null,
  resolvedUtc: null,
}
const ctrAlert = {
  ...spendAlert,
  id: 'alert-ctr',
  campaignId: 'camp-2',
  campaignName: 'Prospecting',
  channel: 'meta',
  metric: 'ctr',
  metricDate: '2026-12-13',
  observed: '0.0072',
  expected: '0.0180',
  severity: 'High',
  explanation: 'CTR fell to 0.40x the 14-day median (robust score 7.1).',
}
const conversionsAlert = {
  ...spendAlert,
  id: 'alert-conv',
  campaignId: 'camp-3',
  campaignName: 'Sponsored Products',
  channel: 'amazon',
  metric: 'conversions',
  observed: '0.0000',
  expected: '48.5000',
  severity: 'Medium',
  explanation: 'Conversions collapsed to 0 against a 14-day median of 48.5.',
}

const orgHandler = http.get('/api/v1/organizations/current', () =>
  HttpResponse.json({
    id: 'org-a',
    name: 'Org A',
    reportingCurrency: 'INR',
    sensitivity: 'Medium',
  }),
)

function listHandler(items: unknown[], seen?: string[]) {
  return http.get('/api/v1/anomalies', ({ request }) => {
    seen?.push(new URL(request.url).search)
    return HttpResponse.json({ items, page: 1, pageSize: 20, total: items.length })
  })
}

async function mountAlerts(
  path: string,
  permissions = ['anomalies.read', 'anomalies.write', 'organizations.current.read'],
  overrides: Parameters<typeof server.use> = [],
) {
  server.use(...overrides, orgHandler)
  const pinia = createPinia()
  const router = createRouter({
    history: createMemoryHistory(),
    routes: [
      { path: '/alerts', component: AlertsView },
      { path: '/campaigns/:id', component: { template: '<p>campaign</p>' } },
    ],
  })
  await router.push(path)
  const wrapper = mount(AlertsView, { global: { plugins: [pinia, router] } })
  const auth = useAuthStore(pinia)
  auth.initClientHooks(() => undefined)
  auth.accessToken = 'access-for-org-a'
  auth.permissions = permissions
  auth.activeOrganization = { id: 'org-a', name: 'Org A', role: 'Owner' }
  return { wrapper, router, auth, pinia }
}

describe('alert formatting (decimal strings, no float)', () => {
  it('CTR fraction renders percent by string point-shift', () => {
    expect(formatRatioPercent('0.0240' as DecimalString)).toBe('2.40%')
    expect(formatRatioPercent('0' as DecimalString)).toBe('0.00%')
    expect(formatRatioPercent('0.0001' as DecimalString)).toBe('0.01%')
    expect(formatRatioPercent('0.00004' as DecimalString)).toBe('0.00%')
    expect(formatRatioPercent('1' as DecimalString)).toBe('100.00%')
    expect(formatRatioPercent('1.5' as DecimalString)).toBe('150.00%')
    expect(formatRatioPercent('0.99995' as DecimalString)).toBe('100.00%')
    expect(formatRatioPercent('-0.024' as DecimalString)).toBe('-2.40%')
    expect(formatRatioPercent(null)).toBe('—')
  })

  it('per-metric observed/expected; unknown metric raw', () => {
    expect(formatAlertValue('spend', '12345.6700' as DecimalString, 'INR')).toBe('INR 12,345.67')
    expect(formatAlertValue('spend', '12345.6700' as DecimalString, '')).toBe('12,345.67')
    expect(formatAlertValue('ctr', '0.0072' as DecimalString, 'INR')).toBe('0.72%')
    expect(formatAlertValue('conversions', '0.0000' as DecimalString, 'INR')).toBe('0')
    expect(formatAlertValue('conversions', '1234.5000' as DecimalString, 'INR')).toBe('1,234.5')
    expect(formatAlertValue('impressions', '42.0000' as DecimalString, 'INR')).toBe('42.0000')
  })

  it('action availability mirrors the state machine', () => {
    expect(availableActions('Open')).toEqual({ acknowledge: true, snooze: true, dismiss: true })
    expect(availableActions('Acknowledged')).toEqual({
      acknowledge: false,
      snooze: true,
      dismiss: true,
    })
    expect(availableActions('Snoozed')).toEqual({
      acknowledge: true,
      snooze: false,
      dismiss: true,
    })
    expect(availableActions('Dismissed')).toEqual({
      acknowledge: false,
      snooze: false,
      dismiss: false,
    })
  })

  it('snooze preset computes UTC instant', () => {
    const now = new Date('2026-12-21T00:00:00Z')
    expect(snoozeUntilIso(7, now)).toBe('2026-12-28T00:00:00.000Z')
    expect(snoozeUntilIso(1, now)).toBe('2026-12-22T00:00:00.000Z')
  })

  it('URL filter parsing defaults and invalid fallback', () => {
    expect(alertQueryFromQuery({})).toEqual({
      status: 'Open',
      severity: 'All',
      page: 1,
      corrected: false,
    })
    expect(alertQueryFromQuery({ status: 'Dismissed', severity: 'High', page: '2' })).toEqual({
      status: 'Dismissed',
      severity: 'High',
      page: 2,
      corrected: false,
    })
    expect(alertQueryFromQuery({ status: 'Bogus', severity: 'Extreme', page: '-2' })).toEqual({
      status: 'Open',
      severity: 'All',
      page: 1,
      corrected: true,
    })
  })
})

describe('alerts list (FR-5.2)', () => {
  it('renders golden rows per metric with explanation verbatim; default Open filter', async () => {
    const seen: string[] = []
    const { wrapper } = await mountAlerts('/alerts', undefined, [
      listHandler([spendAlert, ctrAlert, conversionsAlert], seen),
    ])
    await vi.waitFor(() => expect(wrapper.text()).toContain('Brand Search'))
    expect(wrapper.text()).toContain('INR 12,345.67')
    expect(wrapper.text()).toContain('INR 4,100.00')
    expect(wrapper.text()).toContain('0.72%')
    expect(wrapper.text()).toContain('1.80%')
    expect(wrapper.text()).toContain('48.5')
    expect(wrapper.text()).toContain(spendAlert.explanation)
    expect(wrapper.text()).toContain('Google')
    expect(wrapper.text()).toContain('Meta')
    expect(wrapper.findAll('.severity.high')).toHaveLength(2)
    expect(seen.some((s) => s.includes('status=Open') && s.includes('pageSize=20'))).toBe(true)
  })

  it('shared link filters reflect in controls and request', async () => {
    const seen: string[] = []
    const dismissed = { ...spendAlert, status: 'Dismissed' }
    const { wrapper } = await mountAlerts('/alerts?status=Dismissed&severity=High', undefined, [
      listHandler([dismissed], seen),
    ])
    await vi.waitFor(() => expect(wrapper.text()).toContain('Brand Search'))
    const selects = wrapper.findAll('.filters select')
    expect((selects[0]!.element as HTMLSelectElement).value).toBe('Dismissed')
    expect((selects[1]!.element as HTMLSelectElement).value).toBe('High')
    expect(seen.some((s) => s.includes('status=Dismissed') && s.includes('severity=High'))).toBe(
      true,
    )
    // Dismissed rows offer no actions.
    expect(wrapper.findAll('.actions button')).toHaveLength(0)
  })

  it('invalid filter values fall back with URL correction', async () => {
    const { wrapper, router } = await mountAlerts(
      '/alerts?status=Bogus&severity=Extreme&page=-2',
      undefined,
      [listHandler([])],
    )
    await vi.waitFor(() => expect(wrapper.text()).toContain('No open alerts'))
    expect(router.currentRoute.value.query).toEqual({})
  })

  it('distinguishes empty states and clear-filters recovers', async () => {
    const { wrapper } = await mountAlerts('/alerts?status=Snoozed', undefined, [
      http.get('/api/v1/anomalies', ({ request }) => {
        const status = new URL(request.url).searchParams.get('status')
        const items = status === 'Open' ? [spendAlert] : []
        return HttpResponse.json({ items, page: 1, pageSize: 20, total: items.length })
      }),
    ])
    await vi.waitFor(() => expect(wrapper.text()).toContain('No alerts match these filters'))
    const clear = wrapper.findAll('button').find((b) => b.text() === 'Clear filters')
    await clear!.trigger('click')
    await vi.waitFor(() => expect(wrapper.text()).toContain('Brand Search'))
  })

  it('filter change race: slow first response never overwrites newer', async () => {
    let calls = 0
    const { wrapper } = await mountAlerts('/alerts', undefined, [
      http.get('/api/v1/anomalies', async ({ request }) => {
        calls++
        const status = new URL(request.url).searchParams.get('status')
        if (status === 'Open') {
          await delay(80)
          return HttpResponse.json({
            items: [spendAlert],
            page: 1,
            pageSize: 20,
            total: 1,
          })
        }
        return HttpResponse.json({
          items: [{ ...ctrAlert, status: 'Acknowledged' }],
          page: 1,
          pageSize: 20,
          total: 1,
        })
      }),
    ])
    const statusSelect = wrapper.findAll('.filters select')[0]!
    await statusSelect.setValue('Acknowledged')
    await vi.waitFor(() => expect(wrapper.text()).toContain('Prospecting'))
    await delay(120)
    await flushPromises()
    expect(wrapper.text()).toContain('Prospecting')
    expect(wrapper.text()).not.toContain('Brand Search')
    expect(calls).toBeGreaterThanOrEqual(2)
  })
})

describe('lifecycle actions (FR-5.3)', () => {
  it('viewer sees read-only list, no actions, no banner', async () => {
    const { wrapper } = await mountAlerts(
      '/alerts',
      ['anomalies.read', 'organizations.current.read'],
      [listHandler([spendAlert])],
    )
    await vi.waitFor(() => expect(wrapper.text()).toContain('Brand Search'))
    expect(wrapper.findAll('.actions')).toHaveLength(0)
    expect(wrapper.findAll('tbody button')).toHaveLength(0)
  })

  it('acknowledge exits Open filter with notice and badge decrement', async () => {
    const items = [{ ...spendAlert }, { ...ctrAlert }]
    const { wrapper, pinia } = await mountAlerts('/alerts', undefined, [
      http.get('/api/v1/anomalies', ({ request }) => {
        const params = new URL(request.url).searchParams
        const status = params.get('status')
        const filtered = status ? items.filter((i) => i.status === status) : items
        const pageSize = Number.parseInt(params.get('pageSize') ?? '20', 10)
        return HttpResponse.json({
          items: filtered.slice(0, pageSize),
          page: 1,
          pageSize,
          total: filtered.length,
        })
      }),
      http.post('/api/v1/anomalies/:id/acknowledge', ({ params }) => {
        const item = items.find((i) => i.id === params.id)!
        item.status = 'Acknowledged'
        return HttpResponse.json(item)
      }),
    ])
    await vi.waitFor(() => expect(wrapper.text()).toContain('Brand Search'))
    const store = useAlertsStore(pinia)
    await store.refresh()
    expect(store.openCount).toBe(2)

    const ack = wrapper
      .findAll('button')
      .find((b) => b.attributes('aria-label')?.startsWith('Acknowledge Brand Search'))
    await ack!.trigger('click')
    await vi.waitFor(() => expect(wrapper.text()).toContain('Alert acknowledged'))
    expect(wrapper.find('tbody').text()).not.toContain('Brand Search')
    expect(wrapper.text()).toContain('Prospecting')
    await vi.waitFor(() => expect(store.openCount).toBe(1))
  })

  it('snooze sends preset duration as UTC instant', async () => {
    let body: { snoozeUntilUtc?: string } = {}
    const { wrapper } = await mountAlerts('/alerts', undefined, [
      listHandler([spendAlert]),
      http.post('/api/v1/anomalies/:id/snooze', async ({ request }) => {
        body = (await request.json()) as typeof body
        return HttpResponse.json({
          ...spendAlert,
          status: 'Snoozed',
          snoozedUntilUtc: body.snoozeUntilUtc,
        })
      }),
    ])
    await vi.waitFor(() => expect(wrapper.text()).toContain('Brand Search'))
    const before = Date.now()
    const select = wrapper.find('select[aria-label^="Snooze duration"]')
    await select.setValue('3')
    const snooze = wrapper
      .findAll('button')
      .find((b) => b.attributes('aria-label')?.startsWith('Snooze Brand Search'))
    await snooze!.trigger('click')
    await vi.waitFor(() => expect(wrapper.text()).toContain('Alert snoozed until'))
    const until = new Date(body.snoozeUntilUtc!).getTime()
    const days = (until - before) / (24 * 60 * 60 * 1000)
    expect(days).toBeGreaterThan(2.99)
    expect(days).toBeLessThan(3.01)
  })

  it('dismiss requires confirm naming the FP label; cancel does nothing', async () => {
    let dismissCalls = 0
    const { wrapper } = await mountAlerts('/alerts', undefined, [
      listHandler([spendAlert]),
      http.post('/api/v1/anomalies/:id/dismiss', () => {
        dismissCalls++
        return HttpResponse.json({ ...spendAlert, status: 'Dismissed' })
      }),
    ])
    await vi.waitFor(() => expect(wrapper.text()).toContain('Brand Search'))
    const confirm = vi.spyOn(window, 'confirm').mockReturnValue(false)
    const dismiss = () =>
      wrapper
        .findAll('button')
        .find((b) => b.attributes('aria-label')?.startsWith('Dismiss Brand Search'))!
    await dismiss().trigger('click')
    expect(confirm).toHaveBeenCalledWith(expect.stringContaining('false positive'))
    expect(dismissCalls).toBe(0)
    expect(wrapper.text()).toContain('Brand Search')

    confirm.mockReturnValue(true)
    await dismiss().trigger('click')
    await vi.waitFor(() => expect(wrapper.text()).toContain('Alert dismissed as false positive'))
    expect(dismissCalls).toBe(1)
    confirm.mockRestore()
  })

  it('409 raced dismiss shows problem and refetches', async () => {
    let listCalls = 0
    const { wrapper } = await mountAlerts('/alerts', undefined, [
      http.get('/api/v1/anomalies', () => {
        listCalls++
        const items = listCalls === 1 ? [spendAlert] : []
        return HttpResponse.json({ items, page: 1, pageSize: 20, total: items.length })
      }),
      http.post('/api/v1/anomalies/:id/acknowledge', () =>
        HttpResponse.json(
          {
            type: 'about:blank',
            title: 'Conflict',
            status: 409,
            code: 'anomaly.already_dismissed',
            detail: 'This alert was already dismissed.',
            correlationId: 'corr-9',
          },
          { status: 409, headers: { 'Content-Type': 'application/problem+json' } },
        ),
      ),
    ])
    await vi.waitFor(() => expect(wrapper.text()).toContain('Brand Search'))
    const ack = wrapper
      .findAll('button')
      .find((b) => b.attributes('aria-label')?.startsWith('Acknowledge Brand Search'))
    await ack!.trigger('click')
    await vi.waitFor(() => expect(wrapper.text()).toContain('This alert was already dismissed.'))
    expect(listCalls).toBeGreaterThanOrEqual(2)
    await vi.waitFor(() => expect(wrapper.text()).toContain('No open alerts'))
  })
})

describe('nav badge + dashboard summary', () => {
  async function mountShell(pinia: Pinia, router: Router) {
    return mount(AppShell, { global: { plugins: [pinia, router] } })
  }

  it('badge shows count with accessible name; org switch clears then refetches', async () => {
    server.use(
      http.get('/api/v1/anomalies', ({ request }) => {
        const auth = request.headers.get('authorization') ?? ''
        const total = auth.includes('org-b') ? 1 : 3
        return HttpResponse.json({ items: [], page: 1, pageSize: 1, total })
      }),
    )
    const pinia = createPinia()
    const router = createRouter({
      history: createMemoryHistory(),
      routes: [
        {
          path: '/',
          component: AppShell,
          children: [{ path: '', component: { template: '<p>home</p>' } }],
        },
      ],
    })
    await router.push('/')
    const auth = useAuthStore(pinia)
    auth.initClientHooks(() => undefined)
    auth.accessToken = 'access-for-org-a'
    auth.permissions = ['anomalies.read', 'analytics.read']
    auth.activeOrganization = { id: 'org-a', name: 'Org A', role: 'Owner' }
    auth.memberships = [
      { organizationId: 'org-a', name: 'Org A', role: 'Owner' },
      { organizationId: 'org-b', name: 'Org B', role: 'Viewer' },
    ]
    auth.user = { id: 'user-1', email: 'a@example.com', displayName: 'A User' }
    const wrapper = await mountShell(pinia, router)
    await vi.waitFor(() => expect(wrapper.find('.nav-badge').text()).toBe('3'))
    const link = wrapper.find('a[href="/alerts"]')
    expect(link.attributes('aria-label')).toBe('Alerts, 3 open')

    // Org switch: epoch bump clears immediately, then new count lands.
    auth.accessToken = 'access-for-org-b'
    auth.activeOrganization = { id: 'org-b', name: 'Org B', role: 'Viewer' }
    auth.orgEpoch++
    await vi.waitFor(() => expect(wrapper.find('.nav-badge').text()).toBe('1'))
    expect(wrapper.find('a[href="/alerts"]').attributes('aria-label')).toBe('Alerts, 1 open')
  })

  it('badge hidden at zero and without anomalies.read', async () => {
    server.use(listHandler([]))
    const pinia = createPinia()
    const router = createRouter({
      history: createMemoryHistory(),
      routes: [
        {
          path: '/',
          component: AppShell,
          children: [{ path: '', component: { template: '<p>home</p>' } }],
        },
      ],
    })
    await router.push('/')
    const auth = useAuthStore(pinia)
    auth.initClientHooks(() => undefined)
    auth.accessToken = 'access-for-org-a'
    auth.permissions = ['anomalies.read']
    auth.activeOrganization = { id: 'org-a', name: 'Org A', role: 'Owner' }
    const wrapper = await mountShell(pinia, router)
    await flushPromises()
    expect(wrapper.find('.nav-badge').exists()).toBe(false)
    expect(wrapper.find('a[href="/alerts"]').exists()).toBe(true)

    auth.permissions = ['analytics.read']
    await flushPromises()
    expect(wrapper.find('a[href="/alerts"]').exists()).toBe(false)
  })

  it('dashboard summary shows counts + latest, hidden at zero', async () => {
    server.use(
      ...analyticsHandlers,
      http.get('/api/v1/anomalies', ({ request }) => {
        const severity = new URL(request.url).searchParams.get('severity')
        const total = severity === 'High' ? 2 : 3
        return HttpResponse.json({
          items: severity ? [] : [ctrAlert],
          page: 1,
          pageSize: 1,
          total,
        })
      }),
    )
    const pinia = createPinia()
    const router = createRouter({
      history: createMemoryHistory(),
      routes: [{ path: '/dashboard', component: DashboardView }],
    })
    await router.push('/dashboard')
    const wrapper = mount(DashboardView, { global: { plugins: [pinia, router] } })
    const auth = useAuthStore(pinia)
    auth.initClientHooks(() => undefined)
    auth.accessToken = 'access-for-org-a'
    auth.permissions = ['analytics.read', 'anomalies.read']
    auth.activeOrganization = { id: 'org-a', name: 'Org A', role: 'Owner' }
    await vi.waitFor(() => expect(wrapper.text()).toContain('3 open'))
    expect(wrapper.text()).toContain('2 high severity')
    expect(wrapper.text()).toContain('Prospecting')
    expect(wrapper.find('a[href="/alerts"]').exists()).toBe(true)
  })
})
