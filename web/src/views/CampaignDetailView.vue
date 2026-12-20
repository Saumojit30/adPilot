<script setup lang="ts">
import { computed } from 'vue'
import { RouterLink, useRoute } from 'vue-router'
import { ApiProblem } from '../api/client'
import type { CampaignDailyDto } from '../api/types'
import DateRangePicker from '../components/DateRangePicker.vue'
import EmptyState from '../components/EmptyState.vue'
import ErrorState from '../components/ErrorState.vue'
import LineChart from '../components/LineChart.vue'
import LoadingSkeleton from '../components/LoadingSkeleton.vue'
import PageHeader from '../components/PageHeader.vue'
import { queryString, useFetch } from '../composables/useFetch'
import { useRangeQuery } from '../composables/useRangeQuery'
import type { ChartSeries } from '../lib/chartData'
import { decimalToChartNumber } from '../lib/chartNumbers'
import {
  channelColor,
  channelLabel,
  formatDecimal,
  formatMoneyOrDash,
  formatPercent,
  formatRoas,
} from '../lib/format'

// Campaign drill-down (FR-4.4, US-5): daily chart + table; unknown or
// other-tenant id renders the same not-found state (identical-404
// preserved end to end, design §6).
const route = useRoute()
const { range, setRange, withRange } = useRangeQuery()
const campaignId = computed(() => String(route.params.id ?? ''))

const daily = useFetch<CampaignDailyDto>(() =>
  `/analytics/campaigns/${encodeURIComponent(campaignId.value)}/daily`.concat(
    queryString({ from: range.value.from, to: range.value.to }),
  ),
)

const isNotFound = computed(
  () => daily.error.value instanceof ApiProblem && daily.error.value.status === 404,
)
const currency = computed(() => daily.data.value?.currency ?? '')

const series = computed<ChartSeries[]>(() => {
  const data = daily.data.value
  if (!data) return []
  return [
    {
      name: 'Spend',
      color: channelColor(data.campaign.channel),
      axisIndex: 0,
      points: data.days.map((d) => ({
        date: d.date,
        value: d.hasData ? geometry(d.spend) : null,
        exact: d.spend,
        hasData: d.hasData,
      })),
    },
    {
      name: 'Conversions',
      color: '#10b981',
      axisIndex: 1,
      points: data.days.map((d) => ({
        date: d.date,
        value: d.hasData ? geometry(d.conversions) : null,
        exact: d.conversions,
        hasData: d.hasData,
      })),
    },
  ]
})

// Geometry via the single sanctioned conversion; exact string kept.
function geometry(value: CampaignDailyDto['days'][number]['spend']): number {
  return decimalToChartNumber(value)
}
</script>

<template>
  <p><RouterLink :to="withRange('/campaigns')">← Back to campaigns</RouterLink></p>

  <LoadingSkeleton v-if="daily.loading.value" />
  <EmptyState
    v-else-if="isNotFound"
    title="Campaign not found"
    message="This campaign does not exist in the current organization."
  >
    <RouterLink class="btn" :to="withRange('/campaigns')">Back to campaigns</RouterLink>
  </EmptyState>
  <ErrorState v-else-if="daily.error.value" :problem="daily.error.value" @retry="daily.reload" />
  <template v-else-if="daily.data.value">
    <PageHeader
      :title="daily.data.value.campaign.name"
      :subtitle="`${channelLabel(daily.data.value.campaign.channel)} · ${daily.data.value.campaign.adAccountName} · ${daily.data.value.campaign.status}`"
    />
    <DateRangePicker :range="range" @change="setRange" />

    <section class="card">
      <h2>Daily spend and conversions</h2>
      <LineChart
        :series="series"
        :label="`Daily spend and conversions for ${daily.data.value.campaign.name}`"
        :format-exact="
          (point, s) =>
            !point.hasData
              ? 'No data'
              : s.name === 'Spend'
                ? formatMoneyOrDash(typeof point.exact === 'string' ? point.exact : null, currency)
                : formatDecimal(typeof point.exact === 'string' ? point.exact : null)
        "
      />
    </section>

    <section class="card">
      <h2>Daily metrics</h2>
      <div class="table-scroll">
        <table>
          <thead>
            <tr>
              <th scope="col">Date</th>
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
            <tr
              v-for="day in daily.data.value.days"
              :key="day.date"
              :class="{ 'no-data': !day.hasData }"
            >
              <th scope="row">{{ day.date }}</th>
              <template v-if="day.hasData">
                <td>{{ formatMoneyOrDash(day.spend, currency) }}</td>
                <td>{{ day.impressions.toLocaleString('en-US') }}</td>
                <td>{{ day.clicks.toLocaleString('en-US') }}</td>
                <td>{{ formatPercent(day.ctrPct) }}</td>
                <td>{{ formatDecimal(day.conversions) }}</td>
                <td>{{ formatMoneyOrDash(day.cpa, currency) }}</td>
                <td>{{ formatRoas(day.roas) }}</td>
              </template>
              <td v-else colspan="7" class="muted">No data</td>
            </tr>
          </tbody>
        </table>
      </div>
    </section>
  </template>
</template>

<style scoped>
section.card {
  margin-bottom: 16px;
}
section.card h2 {
  margin-top: 0;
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
tr.no-data {
  opacity: 0.65;
}
</style>
