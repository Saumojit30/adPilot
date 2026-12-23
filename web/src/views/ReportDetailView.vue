<script setup lang="ts">
import { computed, onBeforeUnmount, ref, watch } from 'vue'
import { RouterLink, useRoute, useRouter } from 'vue-router'
import { ApiProblem, apiRequestText } from '../api/client'
import type { ReportDetailDto, ReportToolCallDto } from '../api/types'
import ErrorState from '../components/ErrorState.vue'
import LoadingSkeleton from '../components/LoadingSkeleton.vue'
import PageHeader from '../components/PageHeader.vue'
import { useFetch } from '../composables/useFetch'
import { renderReportMarkdown } from '../lib/markdown'
import {
  copyReportMarkdown,
  isTerminalStatus,
  promptExcerpt,
  violationText,
} from '../lib/reports'
import { useAuthStore } from '../stores/auth'

// Report detail (FR-6.3–6.5, design §6/§7): polls every 3s while
// Queued/Running (stops on terminal state, org switch via epoch
// remount, or unmount), renders sanitized markdown with [tc:N]
// citation links, citations list, tool-call log for Analyst+
// (hidden, not error, for Viewer), failed reason + violations,
// Markdown export download. Content is verbatim post-validator
// text; figures are never reformatted.
const route = useRoute()
const router = useRouter()
const auth = useAuthStore()

const reportId = computed(() => String(route.params.id ?? ''))
const canGenerate = computed(() =>
  auth.permissions.includes('reports.generate'),
)

const detail = useFetch<ReportDetailDto>(() =>
  reportId.value ? `/reports/${reportId.value}` : null,
)
const toolCalls = useFetch<ReportToolCallDto[]>(() =>
  canGenerate.value && reportId.value
    ? `/reports/${reportId.value}/tool-calls`
    : null,
)

const status = computed(() => detail.data.value?.status ?? '')
const isPending = computed(
  () => status.value !== '' && !isTerminalStatus(status.value),
)

// Poll while pending; sequence/epoch guards live in useFetch, and
// the interval is cleared on terminal state or unmount.
let pollTimer: ReturnType<typeof setInterval> | null = null
function stopPolling() {
  if (pollTimer !== null) {
    clearInterval(pollTimer)
    pollTimer = null
  }
}
watch(
  isPending,
  (pending) => {
    if (pending && pollTimer === null) {
      pollTimer = setInterval(() => {
        void detail.reload()
        if (canGenerate.value) void toolCalls.reload()
      }, 3000)
    } else if (!pending) {
      stopPolling()
    }
  },
  { immediate: true },
)
onBeforeUnmount(stopPolling)

const renderedContent = computed(() =>
  detail.data.value?.contentMarkdown
    ? renderReportMarkdown(detail.data.value.contentMarkdown)
    : '',
)

const elapsedHint = computed(() => {
  const created = detail.data.value?.createdUtc
  if (!created || !isPending.value) return ''
  const seconds = Math.max(
    0,
    Math.round((Date.now() - new Date(created).getTime()) / 1000),
  )
  return `Generating… ${seconds}s elapsed. This usually takes under a minute.`
})

const exportError = ref<string | null>(null)
const exporting = ref(false)
async function exportMarkdown(): Promise<void> {
  if (exporting.value) return
  exporting.value = true
  exportError.value = null
  try {
    const text = await apiRequestText(
      `/reports/${reportId.value}/export?format=md`,
    )
    const blob = new Blob([text], { type: 'text/markdown' })
    const url = URL.createObjectURL(blob)
    const anchor = document.createElement('a')
    anchor.href = url
    anchor.download = `report-${reportId.value}.md`
    anchor.click()
    URL.revokeObjectURL(url)
  } catch (e) {
    exportError.value =
      e instanceof ApiProblem ? (e.detail ?? e.message) : 'Export failed'
  } finally {
    exporting.value = false
  }
}

const copied = ref(false)
const copyError = ref<string | null>(null)
let copiedTimer: ReturnType<typeof setTimeout> | null = null
async function copyMarkdown(): Promise<void> {
  const detailData = detail.data.value
  if (!detailData?.contentMarkdown) return
  copyError.value = null
  const ok = await copyReportMarkdown(
    detailData.contentMarkdown,
    detailData.citations,
  )
  if (!ok) {
    copyError.value = 'Copy failed — use Export .md instead.'
    return
  }
  copied.value = true
  if (copiedTimer !== null) clearTimeout(copiedTimer)
  copiedTimer = setTimeout(() => {
    copied.value = false
  }, 2000)
}
onBeforeUnmount(() => {
  if (copiedTimer !== null) clearTimeout(copiedTimer)
})

function generateAgain(): void {
  // Failed rows are immutable history; retry is a new report
  // (decision 4). The list form is pre-filled by hand from here.
  void router.push('/reports')
}
</script>

<template>
  <PageHeader
    title="Report"
    :subtitle="
      detail.data.value ? promptExcerpt(detail.data.value.prompt, 120) : undefined
    "
  />
  <p><RouterLink to="/reports">← All reports</RouterLink></p>

  <LoadingSkeleton v-if="detail.loading.value" />
  <ErrorState
    v-else-if="detail.error.value"
    :problem="detail.error.value"
    @retry="detail.reload"
  />
  <template v-else-if="detail.data.value">
    <section class="card meta">
      <p>
        <span class="status-chip" :class="status.toLowerCase()">{{ status }}</span>
        <span class="muted">
          {{ detail.data.value.from }} → {{ detail.data.value.to }} ·
          requested by {{ detail.data.value.requestedByName }} ·
          {{ detail.data.value.createdUtc.slice(0, 16).replace('T', ' ') }} UTC
        </span>
      </p>
      <p class="prompt">{{ detail.data.value.prompt }}</p>
      <p v-if="isPending" class="muted" role="status">{{ elapsedHint }}</p>
      <p v-if="status === 'Completed'" class="muted">
        Model {{ detail.data.value.modelName ?? '—' }} · prompt
        {{ detail.data.value.promptVersion ?? '—' }}
      </p>
      <div v-if="status === 'Completed'" class="actions">
        <button
          type="button"
          class="btn"
          :disabled="exporting"
          @click="exportMarkdown"
        >
          Export .md
        </button>
        <button type="button" class="btn" @click="copyMarkdown">
          {{ copied ? 'Copied ✓' : 'Copy Markdown' }}
        </button>
        <span v-if="copied" class="muted" role="status">
          Copied to clipboard
        </span>
        <span v-if="copyError" class="error" role="alert">
          {{ copyError }}
        </span>
        <span v-if="exportError" class="error" role="alert">{{ exportError }}</span>
      </div>
    </section>

    <section v-if="status === 'Failed'" class="card failed" role="alert">
      <h2>Generation failed</h2>
      <p>{{ detail.data.value.failureReason ?? 'Unknown failure.' }}</p>
      <ul v-if="detail.data.value.violations.length > 0">
        <li
          v-for="(violation, index) in detail.data.value.violations"
          :key="index"
        >
          {{ violationText(violation) }}
        </li>
      </ul>
      <p class="muted">
        Failed reports are kept as history; generating again creates
        a new report.
      </p>
      <button v-if="canGenerate" type="button" class="btn" @click="generateAgain">
        Generate again
      </button>
    </section>

    <!-- Sanitized by renderReportMarkdown (marked + DOMPurify
         allowlist, citation linkify on text nodes) — never raw.
         The v-html below only ever receives sanitized output. -->
    <!-- eslint-disable vue/no-v-html -->
    <section
      v-if="status === 'Completed'"
      class="card report-content"
      v-html="renderedContent"
    />
    <!-- eslint-enable vue/no-v-html -->

    <section
      v-if="status === 'Completed' && detail.data.value.citations.length > 0"
      class="card"
    >
      <h2>Citations</h2>
      <ol class="citations">
        <li
          v-for="citation in detail.data.value.citations"
          :id="`citation-${citation.toolCallId}`"
          :key="citation.toolCallId"
        >
          [tc:{{ citation.toolCallId }}] {{ citation.toolName }}
        </li>
      </ol>
    </section>

    <section v-if="canGenerate" class="card">
      <h2>Tool-call log</h2>
      <LoadingSkeleton v-if="toolCalls.loading.value" />
      <ErrorState
        v-else-if="toolCalls.error.value"
        :problem="toolCalls.error.value"
        @retry="toolCalls.reload"
      />
      <p
        v-else-if="!toolCalls.data.value || toolCalls.data.value.length === 0"
        class="muted"
      >
        No tool calls recorded yet.
      </p>
      <div v-else class="table-scroll">
        <table>
          <thead>
            <tr>
              <th scope="col">Citation</th>
              <th scope="col">Tool</th>
              <th scope="col">Arguments</th>
              <th scope="col">Rows</th>
              <th scope="col">Latency</th>
              <th scope="col">Outcome</th>
            </tr>
          </thead>
          <tbody>
            <tr v-for="call in toolCalls.data.value" :key="call.toolCallId">
              <td>[tc:{{ call.toolCallId }}]</td>
              <td>{{ call.toolName }}</td>
              <td><code>{{ JSON.stringify(call.arguments) }}</code></td>
              <td>{{ call.rowCount }}</td>
              <td>{{ call.latencyMs }} ms</td>
              <td>{{ call.outcome }}</td>
            </tr>
          </tbody>
        </table>
      </div>
    </section>
  </template>
</template>

<style scoped>
.meta .prompt {
  font-weight: 600;
}
.status-chip {
  font-size: 12px;
  font-weight: 700;
  border-radius: 999px;
  padding: 2px 10px;
  margin-right: 10px;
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
.actions {
  display: flex;
  gap: 12px;
  align-items: center;
}
.error {
  color: var(--danger);
}
.report-content {
  line-height: 1.55;
}
.report-content :deep(table) {
  border-collapse: collapse;
  width: 100%;
  font-size: 14px;
}
.report-content :deep(th),
.report-content :deep(td) {
  text-align: left;
  padding: 8px 10px;
  border-bottom: 1px solid var(--border);
}
.report-content :deep(.citation-link) {
  font-size: 0.85em;
  text-decoration: none;
  white-space: nowrap;
}
.citations {
  list-style: none;
  padding: 0;
}
.citations li {
  padding: 4px 0;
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
code {
  font-size: 12px;
  word-break: break-all;
}
</style>
