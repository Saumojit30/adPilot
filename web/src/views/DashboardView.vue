<script setup lang="ts">
import { computed } from 'vue'
import { RouterLink, useRoute } from 'vue-router'
import type { ChannelsDto, DecimalString, OverviewDto, TrendDto } from '../api/types'
import AlertsSummaryCard from '../components/AlertsSummaryCard.vue'
import DateRangePicker from '../components/DateRangePicker.vue'
import EmptyState from '../components/EmptyState.vue'
import ErrorState from '../components/ErrorState.vue'
import KpiCard from '../components/KpiCard.vue'
import LineChart from '../components/LineChart.vue'
import LoadingSkeleton from '../components/LoadingSkeleton.vue'
import PageHeader from '../components/PageHeader.vue'
import { queryString, useFetch } from '../composables/useFetch'
import { useRangeQuery } from '../composables/useRangeQuery'
import { trendToSeries } from '../lib/chartData'
import {
  channelLabel,
  formatDecimal,
  formatMoneyOrDash,
  formatPercent,
  formatRelativeTime,
  formatRoas,
} from '../lib/format'

// Overview (FR-4.1/4.2, US-4): KPI cards, trend, channel breakdown,
// stale banner, distinguished empty states. All figures format from
// API decimal strings; the UI never re-aggregates (design §6).
const route = useRoute()
const { range, setRange, setQuery, withRange } = useRangeQuery()

const TREND_METRICS = ['spend', 'conversions', 'clicks', 'impressions'] as const
const metric = computed(() => {
  const raw = typeof route.query.metric === 'string' ? route.query.metric : 'spend'
  return (TREND_METRICS as readonly string[]).includes(raw) ? raw : 'spend'
})
const splitByChannel = computed(() => route.query.groupBy === 'channel')

const overview = useFetch<OverviewDto>(
  () => `/analytics/overview${queryString({ from: range.value.from, to: range.value.to })}`,
)
const trend = useFetch<TrendDto>(
  () =>
    `/analytics/trend${queryString({
      from: range.value.from,
      to: range.value.to,
      metric: metric.value,
      groupBy: splitByChannel.value ? 'channel' : 'none',
    })}`,
)
const channels = useFetch<ChannelsDto>(
  () => `/analytics/channels${queryString({ from: range.value.from, to: range.value.to })}`,
)

const currency = computed(() => overview.data.value?.currency ?? '')
const hasAccounts = computed(() => (overview.data.value?.byChannel.length ?? 0) > 0)
const hasAnyData = computed(() =>
  (trend.data.value?.points ?? trend.data.value?.series?.flatMap((s) => s.points) ?? []).some(
    (p) => p.hasData,
  ),
)
const showStaleBanner = computed(() => {
  const o = overview.data.value
  if (!o || !hasAccounts.value) return false
  return o.isStale || o.lastSyncUtc === null
})
const series = computed(() => (trend.data.value ? trendToSeries(trend.data.value) : []))
const updating = computed(
  () => overview.updating.value || trend.updating.value || channels.updating.value,
)

function money(value: DecimalString | number | null): string {
  return typeof value === 'string' ? formatMoneyOrDash(value, currency.value) : '—'
}
function count(value: DecimalString | number | null): string {
  return typeof value === 'string' ? formatDecimal(value) : '—'
}
function roas(value: DecimalString | number | null): string {
  return typeof value === 'string' ? formatRoas(value) : '—'
}
</script>

<template>
  <PageHeader title="Dashboard" :subtitle="`${range.from} to ${range.to}`" />
  <DateRangePicker :range="range" @change="setRange" />
  <p v-if="updating" class="muted updating" role="status">Updating…</p>

  <LoadingSkeleton v-if="overview.loading.value" />
  <ErrorState
    v-else-if="overview.error.value"
    :problem="overview.error.value"
    @retry="overview.reload"
  />
  <template v-else-if="overview.data.value">
    <div v-if="showStaleBanner" class="alert stale" role="alert">
      <template v-if="overview.data.value.lastSyncUtc">
        Data may be stale — last successful sync
        {{ formatRelativeTime(overview.data.value.lastSyncUtc) }} ({{
          overview.data.value.lastSyncUtc
        }}).
      </template>
      <template v-else> Connected accounts have never synced yet. </template>
    </div>

    <EmptyState
      v-if="!hasAccounts"
      title="No ad accounts connected"
      message="Connect a Google, Meta or Amazon account to start seeing performance data."
    >
      <RouterLink class="btn primary" to="/ad-accounts">Connect an account</RouterLink>
    </EmptyState>

    <template v-else>
      <div class="kpi-grid">
        <KpiCard
          label="Spend"
          kind="spend"
          :change="overview.data.value.totals.spend"
          :format="money"
        />
        <KpiCard
          label="Conversions"
          kind="conversions"
          :change="overview.data.value.totals.conversions"
          :format="count"
        />
        <KpiCard
          label="ROAS"
          kind="roas"
          :change="overview.data.value.totals.roas"
          :format="roas"
          null-title="No spend in range"
        />
        <KpiCard
          label="CPA"
          kind="cpa"
          :change="overview.data.value.totals.cpa"
          :format="money"
          null-title="No conversions in range"
        />
      </div>

      <AlertsSummaryCard />

      <section class="card">
        <div class="trend-head">
          <h2>Trend</h2>
          <div class="trend-controls">
            <label>
              Metric
              <select
                :value="metric"
                @change="setQuery({ metric: ($event.target as HTMLSelectElement).value })"
              >
                <option v-for="m in TREND_METRICS" :key="m" :value="m">{{ m }}</option>
              </select>
            </label>
            <label class="split">
              <input
                type="checkbox"
                :checked="splitByChannel"
                @change="
                  setQuery({
                    groupBy: ($event.target as HTMLInputElement).checked ? 'channel' : undefined,
                  })
                "
              />
              Split by channel
            </label>
          </div>
        </div>
        <LoadingSkeleton v-if="trend.loading.value" />
        <ErrorState
          v-else-if="trend.error.value"
          :problem="trend.error.value"
          @retry="trend.reload"
        />
        <EmptyState
          v-else-if="trend.data.value && !hasAnyData"
          title="No data for this range"
          message="Accounts are connected but no metric rows fall in the selected range. Try a wider range or sync an account."
        />
        <LineChart
          v-else-if="trend.data.value"
          :series="series"
          :label="`Daily ${metric} trend`"
          :format-exact="
            (point) =>
              !point.hasData
                ? 'No data'
                : metric === 'spend'
                  ? money(point.exact)
                  : count(point.exact)
          "
        />
      </section>

      <section class="card">
        <h2>Channels</h2>
        <LoadingSkeleton v-if="channels.loading.value" />
        <ErrorState
          v-else-if="channels.error.value"
          :problem="channels.error.value"
          @retry="channels.reload"
        />
        <div v-else-if="channels.data.value" class="table-scroll">
          <table>
            <thead>
              <tr>
                <th scope="col">Channel</th>
                <th scope="col">Spend</th>
                <th scope="col">Impressions</th>
                <th scope="col">Clicks</th>
                <th scope="col">CTR</th>
                <th scope="col">Conversions</th>
                <th scope="col">CPA</th>
                <th scope="col">ROAS</th>
              </tr>
            </thead>
            <tbody>
              <tr v-for="row in channels.data.value.items" :key="row.channel">
                <th scope="row">{{ channelLabel(row.channel) }}</th>
                <td>{{ formatMoneyOrDash(row.spend, currency) }}</td>
                <td>{{ row.impressions.toLocaleString('en-US') }}</td>
                <td>{{ row.clicks.toLocaleString('en-US') }}</td>
                <td>{{ formatPercent(row.ctrPct) }}</td>
                <td>{{ formatDecimal(row.conversions) }}</td>
                <td>{{ formatMoneyOrDash(row.cpa, currency) }}</td>
                <td>{{ formatRoas(row.roas) }}</td>
              </tr>
            </tbody>
          </table>
        </div>
        <p class="muted">
          <RouterLink :to="withRange('/campaigns')">View campaigns</RouterLink>
        </p>
      </section>
    </template>
  </template>
</template>

<style scoped>
.kpi-grid {
  display: grid;
  grid-template-columns: repeat(auto-fit, minmax(200px, 1fr));
  gap: 16px;
  margin-bottom: 16px;
}
section.card {
  margin-bottom: 16px;
}
section.card h2 {
  margin-top: 0;
}
.stale {
  background: var(--surface-2);
  color: var(--text);
  border: 1px solid var(--border);
}
.updating {
  margin: -8px 0 12px;
  font-size: 13px;
}
.trend-head {
  display: flex;
  flex-wrap: wrap;
  gap: 12px;
  align-items: center;
  justify-content: space-between;
}
.trend-controls {
  display: flex;
  gap: 16px;
  align-items: center;
}
.trend-controls select {
  margin-left: 6px;
  padding: 7px 9px;
  border: 1px solid var(--border);
  border-radius: var(--radius);
  background: var(--surface);
  color: var(--text);
  font: inherit;
}
.split {
  display: flex;
  gap: 6px;
  align-items: center;
}
.table-scroll {
  overflow-x: auto;
}
table {
  border-collapse: collapse;
  width: 100%;
  font-size: 14px;
}
th,
td {
  text-align: right;
  padding: 8px 10px;
  border-bottom: 1px solid var(--border);
  white-space: nowrap;
}
th:first-child {
  text-align: left;
}
</style>
