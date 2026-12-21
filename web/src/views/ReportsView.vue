<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { RouterLink, useRoute, useRouter, type LocationQueryRaw } from 'vue-router'
import { ApiProblem, apiRequest } from '../api/client'
import type {
  PagedResponse,
  QueuedReportResponse,
  ReportListItemDto,
} from '../api/types'
import DateRangePicker from '../components/DateRangePicker.vue'
import EmptyState from '../components/EmptyState.vue'
import ErrorState from '../components/ErrorState.vue'
import FormField from '../components/FormField.vue'
import LoadingSkeleton from '../components/LoadingSkeleton.vue'
import PageHeader from '../components/PageHeader.vue'
import SubmitButton from '../components/SubmitButton.vue'
import { queryString, useFetch } from '../composables/useFetch'
import { presetRange, type DateRange } from '../lib/range'
import {
  REPORT_STATUSES,
  promptExcerpt,
  reportQueryFromQuery,
} from '../lib/reports'
import { useAuthStore } from '../stores/auth'

// Reports screen (FR-6.3/6.5, US-7): server-paged history, status
// URL filter state, generate form gated on reports.generate
// (hiding is UX; the API enforces). Generation is async — POST
// queues (202) and the detail page polls (design §6).
const route = useRoute()
const router = useRouter()
const auth = useAuthStore()

const PAGE_SIZE = 20
const canGenerate = computed(() =>
  auth.permissions.includes('reports.generate'),
)

const parsed = computed(() => reportQueryFromQuery(route.query))
const statusFilter = computed(() => parsed.value.status)
const page = computed(() => parsed.value.page)

watch(
  parsed,
  (state) => {
    if (!state.corrected) return
    const query: LocationQueryRaw = { ...route.query }
    if (state.status === 'All') delete query.status
    else query.status = state.status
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

const reports = useFetch<PagedResponse<ReportListItemDto>>(() =>
  '/reports'.concat(
    queryString({
      status: statusFilter.value === 'All' ? undefined : statusFilter.value,
      page: page.value,
      pageSize: PAGE_SIZE,
    }),
  ),
)

const totalPages = computed(() =>
  reports.data.value
    ? Math.max(1, Math.ceil(reports.data.value.total / PAGE_SIZE))
    : 1,
)

// --- Generate form ---------------------------------------------------
const prompt = ref('')
const range = ref<DateRange>(presetRange(7))
const submitting = ref(false)
const formError = ref<string | null>(null)
const fieldErrors = ref<Record<string, string[]>>({})

async function generate(): Promise<void> {
  if (submitting.value) return
  submitting.value = true
  formError.value = null
  fieldErrors.value = {}
  try {
    const queued = await apiRequest<QueuedReportResponse>('/reports', {
      method: 'POST',
      body: { prompt: prompt.value, from: range.value.from, to: range.value.to },
    })
    await router.push(`/reports/${queued.id}`)
  } catch (e) {
    if (e instanceof ApiProblem) {
      fieldErrors.value = e.errors ?? {}
      formError.value = e.detail ?? e.message
    } else {
      formError.value = 'Could not queue the report.'
    }
  } finally {
    submitting.value = false
  }
}

function openReport(event: MouseEvent, report: ReportListItemDto) {
  if ((event.target as HTMLElement).closest('a, button, select, input')) return
  void router.push(`/reports/${report.id}`)
}
</script>

<template>
  <PageHeader
    title="Reports"
    subtitle="AI-generated performance reports with cited figures"
  />

  <section v-if="canGenerate" class="card generate">
    <h2>Generate a report</h2>
    <form @submit.prevent="generate">
      <FormField
        id="report-prompt"
        label="What should the report cover?"
        :error="fieldErrors.prompt?.[0]"
        :hint="`${prompt.length} / 2000 characters`"
      >
        <textarea
          id="report-prompt"
          v-model="prompt"
          rows="3"
          maxlength="2000"
          required
          placeholder="Summarize last week and tell me where to move budget"
        />
      </FormField>
      <DateRangePicker :range="range" @change="range = $event" />
      <p v-if="formError" class="error" role="alert">{{ formError }}</p>
      <SubmitButton :pending="submitting" :disabled="prompt.trim() === ''">
        Generate report
      </SubmitButton>
      <p class="muted">
        Generation runs in the background and usually takes under a
        minute; every figure is cited to its data source.
      </p>
    </form>
  </section>

  <div class="filters">
    <label>
      Status
      <select
        :value="statusFilter"
        @change="
          setQuery({
            status:
              ($event.target as HTMLSelectElement).value === 'All'
                ? undefined
                : ($event.target as HTMLSelectElement).value,
            page: undefined,
          })
        "
      >
        <option value="All">All statuses</option>
        <option v-for="s in REPORT_STATUSES" :key="s" :value="s">{{ s }}</option>
      </select>
    </label>
  </div>

  <LoadingSkeleton v-if="reports.loading.value" />
  <ErrorState
    v-else-if="reports.error.value"
    :problem="reports.error.value"
    @retry="reports.reload"
  />
  <template v-else-if="reports.data.value">
    <EmptyState
      v-if="reports.data.value.total === 0 && statusFilter === 'All'"
      title="No reports yet"
      message="Generate your first report above; it will appear here with its citations."
    />
    <EmptyState
      v-else-if="reports.data.value.total === 0"
      title="No reports match this filter"
      message="Try a different status."
    >
      <button
        type="button"
        class="btn"
        @click="setQuery({ status: undefined, page: undefined })"
      >
        Clear filter
      </button>
    </EmptyState>
    <section v-else class="card">
      <p v-if="reports.updating.value" class="muted" role="status">Updating…</p>
      <div class="table-scroll">
        <table>
          <thead>
            <tr>
              <th scope="col">Status</th>
              <th scope="col">Prompt</th>
              <th scope="col">Range</th>
              <th scope="col">Requested by</th>
              <th scope="col">Created</th>
            </tr>
          </thead>
          <tbody>
            <tr
              v-for="report in reports.data.value.items"
              :key="report.id"
              class="report-row"
              @click="openReport($event, report)"
            >
              <td>
                <span class="status-chip" :class="report.status.toLowerCase()">
                  {{ report.status }}
                </span>
              </td>
              <th scope="row">
                <RouterLink :to="`/reports/${report.id}`">
                  {{ promptExcerpt(report.prompt) }}
                </RouterLink>
              </th>
              <td>{{ report.from }} → {{ report.to }}</td>
              <td>{{ report.requestedByName }}</td>
              <td>{{ report.createdUtc.slice(0, 16).replace('T', ' ') }}</td>
            </tr>
          </tbody>
        </table>
      </div>
      <nav class="pager" aria-label="Report pages">
        <button
          type="button"
          class="btn"
          :disabled="page <= 1"
          @click="setQuery({ page: page - 1 })"
        >
          Previous
        </button>
        <span class="muted">
          Page {{ reports.data.value.page }} of {{ totalPages }} ·
          {{ reports.data.value.total }} reports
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
.generate {
  margin-bottom: 20px;
}
.generate textarea {
  width: 100%;
  box-sizing: border-box;
  padding: 8px 10px;
  border: 1px solid var(--border);
  border-radius: var(--radius);
  background: var(--surface);
  color: var(--text);
  font: inherit;
}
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
.filters select {
  padding: 8px 10px;
  border: 1px solid var(--border);
  border-radius: var(--radius);
  background: var(--surface);
  color: var(--text);
  font: inherit;
}
.error {
  color: var(--danger);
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
.report-row {
  cursor: pointer;
}
.status-chip {
  font-size: 12px;
  font-weight: 700;
  border-radius: 999px;
  padding: 2px 10px;
  background: var(--surface-2);
  border: 1px solid var(--border);
  white-space: nowrap;
}
.status-chip.completed {
  background: var(--success-bg, var(--surface-2));
  color: var(--success, var(--text));
  border-color: transparent;
}
.status-chip.failed {
  background: var(--danger-bg);
  color: var(--danger);
  border-color: transparent;
}
.pager {
  display: flex;
  gap: 12px;
  align-items: center;
  margin-top: 14px;
}
</style>
