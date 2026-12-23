<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { RouterLink, useRoute, useRouter, type LocationQueryRaw } from 'vue-router'
import { ApiProblem, apiRequest } from '../api/client'
import type { AnomalyDto, OrganizationDto, PagedResponse } from '../api/types'
import EmptyState from '../components/EmptyState.vue'
import ErrorState from '../components/ErrorState.vue'
import LoadingSkeleton from '../components/LoadingSkeleton.vue'
import PageHeader from '../components/PageHeader.vue'
import { queryString, useFetch } from '../composables/useFetch'
import {
  ALERT_SEVERITIES,
  ALERT_STATUSES,
  SNOOZE_PRESETS_DAYS,
  alertQueryFromQuery,
  availableActions,
  formatAlertValue,
  metricLabel,
  snoozeUntilIso,
} from '../lib/alerts'
import { channelLabel } from '../lib/format'
import { simulatorRouteForChannel } from '../lib/simulator'
import { useAlertsStore } from '../stores/alerts'
import { useAuthStore } from '../stores/auth'

// Alerts screen (FR-5.2/5.3, US-6): server-paged list over the T10
// API, status/severity URL filter state (decision 3: default Open),
// lifecycle actions gated on anomalies.write (hiding is UX; the API
// enforces). No client anomaly computation and no optimistic status:
// rows reflect server responses only (design §4).
const route = useRoute()
const router = useRouter()
const auth = useAuthStore()
const alertsStore = useAlertsStore()

const PAGE_SIZE = 20
const canWrite = computed(() => auth.permissions.includes('anomalies.write'))

const parsed = computed(() => alertQueryFromQuery(route.query))
const statusFilter = computed(() => parsed.value.status)
const severityFilter = computed(() => parsed.value.severity)
const page = computed(() => parsed.value.page)

// Correct invalid filter values in place, preserving other keys.
watch(
  parsed,
  (state) => {
    if (!state.corrected) return
    const query: LocationQueryRaw = { ...route.query }
    if (state.status === 'Open') delete query.status
    else query.status = state.status
    if (state.severity === 'All') delete query.severity
    else query.severity = state.severity
    if (state.page === 1) delete query.page
    else query.page = state.page
    void router.replace({ query })
  },
  { immediate: true },
)

function setQuery(patch: LocationQueryRaw): void {
  const query: LocationQueryRaw = { ...route.query, ...patch }
  for (const key of Object.keys(query)) {
    if (query[key] === undefined || query[key] === '') delete query[key]
  }
  void router.replace({ query })
}

const alerts = useFetch<PagedResponse<AnomalyDto>>(() =>
  '/anomalies'.concat(
    queryString({
      status: statusFilter.value === 'All' ? undefined : statusFilter.value,
      severity: severityFilter.value === 'All' ? undefined : severityFilter.value,
      page: page.value,
      pageSize: PAGE_SIZE,
    }),
  ),
)
// Reporting currency for spend formatting (AnomalyDto carries none).
const organization = useFetch<OrganizationDto>(() => '/organizations/current')
const currency = computed(() => organization.data.value?.reportingCurrency ?? '')

const totalPages = computed(() =>
  alerts.data.value ? Math.max(1, Math.ceil(alerts.data.value.total / PAGE_SIZE)) : 1,
)
const isDefaultFilter = computed(
  () => statusFilter.value === 'Open' && severityFilter.value === 'All',
)
const isUnfiltered = computed(() => statusFilter.value === 'All' && severityFilter.value === 'All')

function clearFilters() {
  setQuery({ status: undefined, severity: undefined, page: undefined })
}

function statusChip(alert: AnomalyDto): string {
  if (alert.status === 'Snoozed' && alert.snoozedUntilUtc) {
    return `Snoozed until ${alert.snoozedUntilUtc.slice(0, 10)}`
  }
  return alert.status
}

// --- Lifecycle actions -------------------------------------------------
const busyId = ref<string | null>(null)
const notice = ref<string | null>(null)
const actionError = ref<string | null>(null)
const snoozeDays = ref<Record<string, number>>({})

function snoozeChoice(alert: AnomalyDto): number {
  return snoozeDays.value[alert.id] ?? 7
}

async function runAction(
  alert: AnomalyDto,
  action: 'acknowledge' | 'snooze' | 'dismiss',
  body?: unknown,
): Promise<void> {
  if (busyId.value !== null) return
  busyId.value = alert.id
  notice.value = null
  actionError.value = null
  try {
    const updated = await apiRequest<AnomalyDto>(`/anomalies/${alert.id}/${action}`, {
      method: 'POST',
      ...(body !== undefined ? { body } : {}),
    })
    // Replace the row with the server DTO; if the new status exits
    // the current filter the row leaves with feedback, never silently.
    const current = alerts.data.value
    if (current) {
      const exitsFilter = statusFilter.value !== 'All' && updated.status !== statusFilter.value
      const items = exitsFilter
        ? current.items.filter((item) => item.id !== updated.id)
        : current.items.map((item) => (item.id === updated.id ? updated : item))
      alerts.data.value = {
        ...current,
        items,
        total: exitsFilter ? Math.max(0, current.total - 1) : current.total,
      }
      if (exitsFilter && items.length === 0 && current.total - 1 > 0 && page.value > 1) {
        setQuery({ page: page.value - 1 })
      }
    }
    notice.value =
      action === 'acknowledge'
        ? `Alert acknowledged: ${alert.campaignName} ${metricLabel(alert.metric)}.`
        : action === 'snooze'
          ? `Alert snoozed until ${(updated.snoozedUntilUtc ?? '').slice(0, 10)}: ${alert.campaignName} ${metricLabel(alert.metric)}.`
          : `Alert dismissed as false positive: ${alert.campaignName} ${metricLabel(alert.metric)}.`
    void alertsStore.refresh()
  } catch (e) {
    actionError.value = e instanceof ApiProblem ? (e.detail ?? e.message) : 'Action failed'
    // Raced another user (409) or row gone/not ours (identical 404):
    // show the problem and refetch server truth (design §4).
    if (e instanceof ApiProblem && (e.status === 409 || e.status === 404)) {
      await alerts.reload()
      void alertsStore.refresh()
    }
  } finally {
    busyId.value = null
  }
}

function acknowledge(alert: AnomalyDto) {
  void runAction(alert, 'acknowledge')
}
function snooze(alert: AnomalyDto) {
  void runAction(alert, 'snooze', { snoozeUntilUtc: snoozeUntilIso(snoozeChoice(alert)) })
}
function dismiss(alert: AnomalyDto) {
  const confirmed = window.confirm(
    'Dismiss as false positive? This labels the alert for detector tuning and cannot be undone from here.',
  )
  if (confirmed) void runAction(alert, 'dismiss')
}

function openCampaign(event: MouseEvent, alert: AnomalyDto) {
  // Row click drills down; clicks on controls/links keep their job.
  if ((event.target as HTMLElement).closest('a, button, select, input')) return
  void router.push(`/campaigns/${alert.campaignId}`)
}
</script>

<template>
  <PageHeader title="Alerts" subtitle="Anomalies detected in campaign performance" />

  <div class="filters">
    <label>
      Status
      <select
        :value="statusFilter"
        @change="
          setQuery({
            status:
              ($event.target as HTMLSelectElement).value === 'Open'
                ? undefined
                : ($event.target as HTMLSelectElement).value,
            page: undefined,
          })
        "
      >
        <option v-for="s in ALERT_STATUSES" :key="s" :value="s">{{ s }}</option>
        <option value="All">All statuses</option>
      </select>
    </label>
    <label>
      Severity
      <select
        :value="severityFilter"
        @change="
          setQuery({
            severity:
              ($event.target as HTMLSelectElement).value === 'All'
                ? undefined
                : ($event.target as HTMLSelectElement).value,
            page: undefined,
          })
        "
      >
        <option value="All">All severities</option>
        <option v-for="s in ALERT_SEVERITIES" :key="s" :value="s">{{ s }}</option>
      </select>
    </label>
  </div>

  <p v-if="notice" class="notice" role="status">{{ notice }}</p>
  <p v-if="actionError" class="error" role="alert">{{ actionError }}</p>

  <LoadingSkeleton v-if="alerts.loading.value" />
  <ErrorState v-else-if="alerts.error.value" :problem="alerts.error.value" @retry="alerts.reload" />
  <template v-else-if="alerts.data.value">
    <EmptyState
      v-if="alerts.data.value.total === 0 && isDefaultFilter"
      title="No open alerts"
      message="Nothing needs attention right now. New anomalies appear here after a sync detects them."
    />
    <EmptyState
      v-else-if="alerts.data.value.total === 0 && isUnfiltered"
      title="No alerts yet"
      message="The detector has not flagged anything. Alerts appear after a connected account syncs anomalous data."
    />
    <EmptyState
      v-else-if="alerts.data.value.total === 0"
      title="No alerts match these filters"
      message="Try a different status or severity."
    >
      <button type="button" class="btn" @click="clearFilters">Clear filters</button>
    </EmptyState>
    <section v-else class="card">
      <p v-if="alerts.updating.value" class="muted" role="status">Updating…</p>
      <div class="table-scroll">
        <table>
          <thead>
            <tr>
              <th scope="col">Severity</th>
              <th scope="col">Status</th>
              <th scope="col">Metric</th>
              <th scope="col">Campaign</th>
              <th scope="col">Date</th>
              <th scope="col">Observed</th>
              <th scope="col">Expected</th>
              <th scope="col">Explanation</th>
              <th v-if="canWrite" scope="col">Actions</th>
            </tr>
          </thead>
          <tbody>
            <tr
              v-for="alert in alerts.data.value.items"
              :key="alert.id"
              class="alert-row"
              @click="openCampaign($event, alert)"
            >
              <td>
                <span class="severity" :class="alert.severity.toLowerCase()">
                  {{ alert.severity }}
                </span>
              </td>
              <td>{{ statusChip(alert) }}</td>
              <td>{{ metricLabel(alert.metric) }}</td>
              <th scope="row">
                <RouterLink :to="`/campaigns/${alert.campaignId}`">
                  {{ alert.campaignName }}
                </RouterLink>
                <span class="muted channel">{{ channelLabel(alert.channel) }}</span>
                <RouterLink
                  class="sim-link"
                  :to="simulatorRouteForChannel(alert.channel)"
                  :aria-label="`Open ${channelLabel(alert.channel)} in Budget Simulator`"
                >
                  Open in Simulator
                </RouterLink>
              </th>
              <td>{{ alert.metricDate }}</td>
              <td>{{ formatAlertValue(alert.metric, alert.observed, currency) }}</td>
              <td>{{ formatAlertValue(alert.metric, alert.expected, currency) }}</td>
              <td class="explanation">{{ alert.explanation }}</td>
              <td v-if="canWrite" class="actions">
                <button
                  v-if="availableActions(alert.status).acknowledge"
                  type="button"
                  class="btn"
                  :disabled="busyId === alert.id"
                  :aria-label="`Acknowledge ${alert.campaignName} ${metricLabel(alert.metric)} alert`"
                  @click="acknowledge(alert)"
                >
                  Acknowledge
                </button>
                <span v-if="availableActions(alert.status).snooze" class="snooze">
                  <select
                    :value="snoozeChoice(alert)"
                    :disabled="busyId === alert.id"
                    :aria-label="`Snooze duration for ${alert.campaignName} ${metricLabel(alert.metric)} alert`"
                    @change="
                      snoozeDays[alert.id] = Number.parseInt(
                        ($event.target as HTMLSelectElement).value,
                        10,
                      )
                    "
                  >
                    <option v-for="days in SNOOZE_PRESETS_DAYS" :key="days" :value="days">
                      {{ days }}d
                    </option>
                  </select>
                  <button
                    type="button"
                    class="btn"
                    :disabled="busyId === alert.id"
                    :aria-label="`Snooze ${alert.campaignName} ${metricLabel(alert.metric)} alert`"
                    @click="snooze(alert)"
                  >
                    Snooze
                  </button>
                </span>
                <button
                  v-if="availableActions(alert.status).dismiss"
                  type="button"
                  class="btn"
                  :disabled="busyId === alert.id"
                  :aria-label="`Dismiss ${alert.campaignName} ${metricLabel(alert.metric)} alert`"
                  @click="dismiss(alert)"
                >
                  Dismiss
                </button>
              </td>
            </tr>
          </tbody>
        </table>
      </div>
      <nav class="pager" aria-label="Alert pages">
        <button
          type="button"
          class="btn"
          :disabled="page <= 1"
          @click="setQuery({ page: page - 1 })"
        >
          Previous
        </button>
        <span class="muted">
          Page {{ alerts.data.value.page }} of {{ totalPages }} ·
          {{ alerts.data.value.total }} alerts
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
.filters label {
  display: grid;
  gap: 4px;
  font-size: 13px;
  font-weight: 600;
}
.filters select,
.snooze select {
  padding: 8px 10px;
  border: 1px solid var(--border);
  border-radius: var(--radius);
  background: var(--surface);
  color: var(--text);
  font: inherit;
}
.notice {
  background: var(--surface-2);
  border: 1px solid var(--border);
  border-radius: var(--radius);
  padding: 10px 14px;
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
  text-align: left;
  padding: 8px 10px;
  border-bottom: 1px solid var(--border);
  vertical-align: top;
}
.alert-row {
  cursor: pointer;
}
.channel {
  display: block;
  font-weight: 400;
  font-size: 12px;
}
.explanation {
  min-width: 260px;
}
.severity {
  font-size: 12px;
  font-weight: 700;
  border-radius: 999px;
  padding: 2px 10px;
  background: var(--surface-2);
  border: 1px solid var(--border);
}
.severity.high {
  background: var(--danger-bg);
  color: var(--danger);
  border-color: transparent;
}
.actions {
  white-space: nowrap;
}
.actions .btn {
  margin-right: 6px;
}
.snooze {
  display: inline-flex;
  gap: 4px;
  margin-right: 6px;
}
.pager {
  display: flex;
  gap: 12px;
  align-items: center;
  margin-top: 14px;
}
.sim-link {
  display: block;
  font-size: 12px;
  margin-top: 2px;
}
</style>
