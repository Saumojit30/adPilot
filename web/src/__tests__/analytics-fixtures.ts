import { http, HttpResponse } from 'msw'

// Contract-shaped analytics fixtures (api-contract overview example +
// T7 semantics). Channel split sums to total per day (US-4); one
// hasData=false day and one zero-with-data day pin the gap semantics.

export const overviewFixture = {
  range: { from: '2026-12-01', to: '2026-12-07' },
  previousRange: { from: '2026-11-24', to: '2026-11-30' },
  currency: 'INR',
  asOfUtc: '2026-12-08T02:10:00Z',
  totals: {
    spend: { value: '412350.00', previous: '380100.00', changePct: 8.49 },
    impressions: { value: 100000, previous: 90000, changePct: 11.11 },
    clicks: { value: 5000, previous: 4800, changePct: 4.17 },
    conversions: { value: '1284', previous: '1310', changePct: -1.98 },
    revenue: { value: '1410000.00', previous: '1410000.00', changePct: 0 },
    ctrPct: { value: '5', previous: '5.3333', changePct: -6.25 },
    cpc: { value: '82.47', previous: '79.19', changePct: 4.14 },
    cpm: { value: '4123.50', previous: '4223.33', changePct: -2.36 },
    cvrPct: { value: '25.68', previous: '27.2917', changePct: -5.9 },
    cpa: { value: '321.14', previous: '290.15', changePct: 10.68 },
    roas: { value: '3.42', previous: '3.71', changePct: -7.82 },
  },
  byChannel: [
    {
      channel: 'google',
      spend: '220000.00',
      impressions: 60000,
      clicks: 3000,
      conversions: '700',
      revenue: '858000.00',
      ctrPct: '5',
      cpc: '73.33',
      cpm: '3666.67',
      cvrPct: '23.3333',
      cpa: '314.29',
      roas: '3.9',
    },
    {
      channel: 'meta',
      spend: '192350.00',
      impressions: 40000,
      clicks: 2000,
      conversions: '584',
      revenue: '552000.00',
      ctrPct: '5',
      cpc: '96.18',
      cpm: '4808.75',
      cvrPct: '29.2',
      cpa: '329.37',
      roas: '2.87',
    },
  ],
  lastSyncUtc: '2026-12-08T01:45:00Z',
  isStale: false,
}

export const trendFixture = {
  range: { from: '2026-12-01', to: '2026-12-07' },
  metric: 'spend',
  groupBy: 'none',
  currency: 'INR',
  points: [
    { date: '2026-12-01', value: '100.00', hasData: true },
    { date: '2026-12-02', value: '0.00', hasData: true },
    { date: '2026-12-03', value: '0.00', hasData: false },
    { date: '2026-12-04', value: '150.50', hasData: true },
  ],
  series: null,
}

export const trendSplitFixture = {
  range: { from: '2026-12-01', to: '2026-12-02' },
  metric: 'spend',
  groupBy: 'channel',
  currency: 'INR',
  points: null,
  series: [
    {
      channel: 'google',
      points: [
        { date: '2026-12-01', value: '60.00', hasData: true },
        { date: '2026-12-02', value: '70.00', hasData: true },
      ],
    },
    {
      channel: 'meta',
      points: [
        { date: '2026-12-01', value: '40.00', hasData: true },
        { date: '2026-12-02', value: '30.00', hasData: true },
      ],
    },
  ],
}

export const channelsFixture = {
  range: overviewFixture.range,
  currency: 'INR',
  items: overviewFixture.byChannel,
}

export const campaignsFixture = {
  range: overviewFixture.range,
  currency: 'INR',
  items: [
    {
      id: 'camp-1',
      name: 'Brand Search',
      channel: 'google',
      status: 'Active',
      adAccountId: 'acc-1',
      adAccountName: 'Org A Google',
      spend: '9000.00',
      impressions: 10000,
      clicks: 500,
      conversions: '100',
      revenue: '40000.00',
      ctrPct: '5',
      cpc: '18.00',
      cpm: '900.00',
      cvrPct: '20',
      cpa: '90.00',
      roas: '4.4444',
    },
    {
      id: 'camp-2',
      name: 'Prospecting',
      channel: 'meta',
      status: 'Paused',
      adAccountId: 'acc-2',
      adAccountName: 'Org A Meta',
      spend: '5000.00',
      impressions: 20000,
      clicks: 200,
      conversions: '0',
      revenue: '0.00',
      ctrPct: '1',
      cpc: '25.00',
      cpm: '250.00',
      cvrPct: '0',
      cpa: null,
      roas: '0',
    },
  ],
  page: 1,
  pageSize: 25,
  total: 2,
}

export const campaignDailyFixture = {
  campaign: {
    id: 'camp-1',
    name: 'Brand Search',
    channel: 'google',
    status: 'Active',
    adAccountId: 'acc-1',
    adAccountName: 'Org A Google',
  },
  range: overviewFixture.range,
  currency: 'INR',
  days: [
    {
      date: '2026-12-01',
      hasData: true,
      spend: '100.00',
      impressions: 1000,
      clicks: 50,
      conversions: '10',
      revenue: '450.00',
      ctrPct: '5',
      cpc: '2.00',
      cpm: '100.00',
      cvrPct: '20',
      cpa: '10.00',
      roas: '4.5',
    },
    {
      date: '2026-12-02',
      hasData: false,
      spend: '0.00',
      impressions: 0,
      clicks: 0,
      conversions: '0',
      revenue: '0.00',
      ctrPct: null,
      cpc: null,
      cpm: null,
      cvrPct: null,
      cpa: null,
      roas: null,
    },
  ],
}

export const adAccountsFixture = [
  {
    id: 'acc-1',
    channel: 'google',
    externalAccountId: 'g-123',
    displayName: 'Org A Google',
    currency: 'INR',
    status: 'Connected',
    lastSyncUtc: '2026-12-08T01:45:00Z',
    lastError: null,
  },
]

export const analyticsHandlers = [
  http.get('/api/v1/analytics/overview', () => HttpResponse.json(overviewFixture)),
  http.get('/api/v1/analytics/trend', ({ request }) => {
    const url = new URL(request.url)
    return HttpResponse.json(
      url.searchParams.get('groupBy') === 'channel' ? trendSplitFixture : trendFixture,
    )
  }),
  http.get('/api/v1/analytics/channels', () => HttpResponse.json(channelsFixture)),
  http.get('/api/v1/analytics/campaigns', () => HttpResponse.json(campaignsFixture)),
  http.get('/api/v1/analytics/campaigns/:id/daily', ({ params }) =>
    params.id === 'camp-1'
      ? HttpResponse.json(campaignDailyFixture)
      : HttpResponse.json(
          {
            type: 'about:blank',
            title: 'Not found',
            status: 404,
            code: 'not_found',
            correlationId: 'corr-1',
          },
          { status: 404, headers: { 'Content-Type': 'application/problem+json' } },
        ),
  ),
  http.get('/api/v1/ad-accounts', () => HttpResponse.json(adAccountsFixture)),
]
