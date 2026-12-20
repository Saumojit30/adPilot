<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { RouterLink, useRoute } from 'vue-router'
import type { CampaignsDto } from '../api/types'
import DateRangePicker from '../components/DateRangePicker.vue'
import EmptyState from '../components/EmptyState.vue'
import ErrorState from '../components/ErrorState.vue'
import LoadingSkeleton from '../components/LoadingSkeleton.vue'
import PageHeader from '../components/PageHeader.vue'
import { queryString, useFetch } from '../composables/useFetch'
import { useRangeQuery } from '../composables/useRangeQuery'
import {
  channelLabel,
  formatDecimal,
  formatMoneyOrDash,
  formatPercent,
  formatRoas,
} from '../lib/format'

// Campaign table (FR-4.3, US-5): server pagination/sort/filter only —
// the client never sorts or filters a page locally (design §6).
// State in URL query; back navigation restores the table exactly.
const route = useRoute()
const { range, setRange, setQuery } = useRangeQuery()

const CHANNELS = ['google', 'meta', 'amazon'] as const
const STATUSES = ['active', 'paused', 'archived'] as const
const SORT_FIELDS = [
  'spend',
  'impressions',
  'clicks',
  'conversions',
  'revenue',
  'ctr',
  'cpc',
  'cpm',
  'cvr',
  'cpa',
  'roas',
  'name',
] as const

function queryValue(key: string): string | undefined {
  const value = route.query[key]
  return typeof value === 'string' && value !== '' ? value : undefined
}

const channel = computed(() => {
  const raw = queryValue('channel')
  return raw && (CHANNELS as readonly string[]).includes(raw) ? raw : undefined
})
const status = computed(() => {
  const raw = queryValue('status')
  return raw && (STATUSES as readonly string[]).includes(raw) ? raw : undefined
})
const search = computed(() => queryValue('search'))
const sort = computed(() => {
  const raw = queryValue('sort') ?? '-spend'
  const field = raw.replace(/^-/, '')
  return (SORT_FIELDS as readonly string[]).includes(field) ? raw : '-spend'
})
const page = computed(() => {
  const raw = queryValue('page')
  const parsed = raw === undefined ? 1 : Number.parseInt(raw, 10)
  return Number.isInteger(parsed) && parsed >= 1 ? parsed : 1
})
const PAGE_SIZE = 25

const campaigns = useFetch<CampaignsDto>(() =>
  '/analytics/campaigns'.concat(
    queryString({
      from: range.value.from,
      to: range.value.to,
      channel: channel.value,
      status: status.value,
      search: search.value,
      sort: sort.value,
      page: page.value,
      pageSize: PAGE_SIZE,
    }),
  ),
)

const currency = computed(() => campaigns.data.value?.currency ?? '')
const totalPages = computed(() =>
  campaigns.data.value ? Math.max(1, Math.ceil(campaigns.data.value.total / PAGE_SIZE)) : 1,
)
const hasFilters = computed(
  () => channel.value !== undefined || status.value !== undefined || search.value !== undefined,
)

// Debounced search (300 ms), resets to page 1 (design §6).
const searchInput = ref(search.value ?? '')
let searchTimer: ReturnType<typeof setTimeout> | null = null
watch(searchInput, (value) => {
  if (searchTimer) clearTimeout(searchTimer)
  searchTimer = setTimeout(() => {
    if ((value || undefined) !== search.value) {
      setQuery({ search: value || undefined, page: undefined })
    }
  }, 300)
})
watch(search, (value) => {
  if ((value ?? '') !== searchInput.value) searchInput.value = value ?? ''
})

function toggleSort(field: string) {
  const next = sort.value === `-${field}` ? field : `-${field}`
  setQuery({ sort: next, page: undefined })
}
function ariaSort(field: string): 'ascending' | 'descending' | 'none' {
  if (sort.value === field) return 'ascending'
  if (sort.value === `-${field}`) return 'descending'
  return 'none'
}
function sortMark(field: string): string {
  return sort.value === `-${field}` ? ' ↓' : sort.value === field ? ' ↑' : ''
}
function clearFilters() {
  searchInput.value = ''
  setQuery({ channel: undefined, status: undefined, search: undefined, page: undefined })
}
</script>

<template>
  <PageHeader title="Campaigns" :subtitle="`${range.from} to ${range.to}`" />
  <DateRangePicker :range="range" @change="setRange" />

  <div class="filters">
    <div class="chips" role="group" aria-label="Channel filter">
      <button
        type="button"
        class="btn chip"
        :class="{ active: channel === undefined }"
        @click="setQuery({ channel: undefined, page: undefined })"
      >
        All channels
      </button>
      <button
        v-for="c in CHANNELS"
        :key="c"
        type="button"
        class="btn chip"
        :class="{ active: channel === c }"
        :aria-pressed="channel === c"
        @click="setQuery({ channel: c, page: undefined })"
      >
        {{ channelLabel(c) }}
      </button>
    </div>
    <label>
      Status
      <select
        :value="status ?? ''"
        @change="
          setQuery({
            status: ($event.target as HTMLSelectElement).value || undefined,
            page: undefined,
          })
        "
      >
        <option value="">All statuses</option>
        <option v-for="s in STATUSES" :key="s" :value="s">{{ s }}</option>
      </select>
    </label>
    <label>
      Search
      <input v-model="searchInput" type="search" placeholder="Campaign name" />
    </label>
  </div>

  <LoadingSkeleton v-if="campaigns.loading.value" />
  <ErrorState
    v-else-if="campaigns.error.value"
    :problem="campaigns.error.value"
    @retry="campaigns.reload"
  />
  <template v-else-if="campaigns.data.value">
    <EmptyState
      v-if="campaigns.data.value.total === 0 && hasFilters"
      title="No campaigns match these filters"
      message="Try a different channel, status or search term."
    >
      <button type="button" class="btn" @click="clearFilters">Clear filters</button>
    </EmptyState>
    <EmptyState
      v-else-if="campaigns.data.value.total === 0"
      title="No campaigns yet"
      message="Campaigns appear after a connected account syncs. Connect or sync an account to populate this table."
    >
      <RouterLink class="btn primary" to="/ad-accounts">Ad accounts</RouterLink>
    </EmptyState>
    <section v-else class="card">
      <p v-if="campaigns.updating.value" class="muted" role="status">Updating…</p>
      <div class="table-scroll">
        <table>
          <thead>
            <tr>
              <th scope="col" :aria-sort="ariaSort('name')">
                <button type="button" class="sort" @click="toggleSort('name')">
                  Campaign{{ sortMark('name') }}
                </button>
              </th>
              <th scope="col">Channel</th>
              <th scope="col">Status</th>
              <th scope="col" :aria-sort="ariaSort('spend')">
                <button type="button" class="sort" @click="toggleSort('spend')">
                  Spend{{ sortMark('spend') }}
                </button>
              </th>
              <th scope="col" :aria-sort="ariaSort('impressions')">
                <button type="button" class="sort" @click="toggleSort('impressions')">
                  Impressions{{ sortMark('impressions') }}
                </button>
              </th>
              <th scope="col" :aria-sort="ariaSort('clicks')">
                <button type="button" class="sort" @click="toggleSort('clicks')">
                  Clicks{{ sortMark('clicks') }}
                </button>
              </th>
              <th scope="col" :aria-sort="ariaSort('ctr')">
                <button type="button" class="sort" @click="toggleSort('ctr')">
                  CTR{{ sortMark('ctr') }}
                </button>
              </th>
              <th scope="col" :aria-sort="ariaSort('conversions')">
                <button type="button" class="sort" @click="toggleSort('conversions')">
                  Conversions{{ sortMark('conversions') }}
                </button>
              </th>
              <th scope="col" :aria-sort="ariaSort('cpa')">
                <button type="button" class="sort" @click="toggleSort('cpa')">
                  CPA{{ sortMark('cpa') }}
                </button>
              </th>
              <th scope="col" :aria-sort="ariaSort('roas')">
                <button type="button" class="sort" @click="toggleSort('roas')">
                  ROAS{{ sortMark('roas') }}
                </button>
              </th>
            </tr>
          </thead>
          <tbody>
            <tr v-for="row in campaigns.data.value.items" :key="row.id">
              <th scope="row">
                <RouterLink
                  :to="{
                    path: `/campaigns/${row.id}`,
                    query: { from: range.from, to: range.to },
                  }"
                >
                  {{ row.name }}
                </RouterLink>
                <span class="muted account">{{ row.adAccountName }}</span>
              </th>
              <td>{{ channelLabel(row.channel) }}</td>
              <td>{{ row.status }}</td>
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
      <nav class="pager" aria-label="Campaign pages">
        <button
          type="button"
          class="btn"
          :disabled="page <= 1"
          @click="setQuery({ page: page - 1 })"
        >
          Previous
        </button>
        <span class="muted">
          Page {{ campaigns.data.value.page }} of {{ totalPages }} ·
          {{ campaigns.data.value.total }} campaigns
        </span>
        <button
          type="button"
          class="btn"
          :disabled="page >= totalPages"
          @click="setQuery({ page: page + 1 })"
        >
          Next
        </button>
      </nav>
    </section>
  </template>
</template>

<style scoped>
.filters {
  display: flex;
  flex-wrap: wrap;
  gap: 16px;
  align-items: end;
  margin-bottom: 16px;
}
.chips {
  display: flex;
  gap: 6px;
  flex-wrap: wrap;
}
.chip.active {
  background: var(--accent);
  color: var(--accent-text);
  border-color: transparent;
}
.filters label {
  display: grid;
  gap: 4px;
  font-size: 13px;
  font-weight: 600;
}
.filters select,
.filters input {
  padding: 8px 10px;
  border: 1px solid var(--border);
  border-radius: var(--radius);
  background: var(--surface);
  color: var(--text);
  font: inherit;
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
.account {
  display: block;
  font-weight: 400;
  font-size: 12px;
}
.sort {
  background: none;
  border: none;
  font: inherit;
  font-weight: 600;
  color: inherit;
  cursor: pointer;
  padding: 0;
}
.pager {
  display: flex;
  gap: 12px;
  align-items: center;
  margin-top: 14px;
}
</style>
