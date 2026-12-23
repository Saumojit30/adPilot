<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, ref, watch } from 'vue'
import { useRoute, useRouter, type LocationQueryRaw } from 'vue-router'
import { ApiProblem, apiRequest } from '../api/client'
import type {
  DecimalString,
  PagedResponse,
  ScenarioListItemDto,
  SimulationBaselineDto,
  SimulationProjectDto,
} from '../api/types'
import EmptyState from '../components/EmptyState.vue'
import ErrorState from '../components/ErrorState.vue'
import LoadingSkeleton from '../components/LoadingSkeleton.vue'
import PageHeader from '../components/PageHeader.vue'
import SimulatorChart from '../components/SimulatorChart.vue'
import { queryString, useFetch } from '../composables/useFetch'
import {
  channelColor,
  channelLabel,
  formatDecimal,
  formatMoneyOrDash,
  formatRoas,
} from '../lib/format'
import { formatMoney } from '../lib/money'
import {
  SIM_WINDOWS,
  centsFromDecimalString,
  decimalStringFromCents,
  reasonCopy,
  redistributeTotalLock,
  simChannelFromQuery,
  simWindowFromQuery,
  simulationProjectRequest,
  simulationSaveScenarioRequest,
  warningCopy,
} from '../lib/simulator'
import { useAuthStore } from '../stores/auth'

// Budget simulator (T16 design §8): baseline curves fitted
// server-side, sliders in integer cents, projections debounced
// 250 ms with sequence + org-epoch guards. Confidence and warnings
// are always rendered next to projected figures — a projection is
// never shown bare. Save/accept/reject gated on simulations.save
// (hiding is UX; the API enforces).
const route = useRoute()
const router = useRouter()
const auth = useAuthStore()

const canSave = computed(() => auth.permissions.includes('simulations.save'))

const parsed = computed(() => simWindowFromQuery(route.query))
const days = computed(() => parsed.value.days)

watch(
  parsed,
  (state) => {
    if (!state.corrected) return
    const query: LocationQueryRaw = { ...route.query }
    delete query.windowDays
    if (state.days === 30) delete query.days
    else query.days = state.days
    void router.replace({ query })
  },
  { immediate: true },
)

function setDays(value: number): void {
  const query: LocationQueryRaw = { ...route.query }
  delete query.windowDays
  if (value === 30) delete query.days
  else query.days = value
  void router.replace({ query })
}

const baseline = useFetch<SimulationBaselineDto>(
  () => `/simulations/baseline${queryString({ days: days.value })}`,
)

const currency = computed(() => baseline.data.value?.currency ?? 'INR')
const channels = computed(() => baseline.data.value?.channels ?? [])

// Alert deep-link context (?channel=google): highlight that
// channel's row once the baseline confirms it exists; unknown
// channels are ignored. Display only — math is untouched.
const focusChannel = computed(() => {
  const requested = simChannelFromQuery(route.query)
  if (!requested) return null
  return channels.value.some((c) => c.channel === requested)
    ? requested
    : null
})
watch(focusChannel, (channel) => {
  if (!channel) return
  void nextTick(() => {
    document
      .querySelector(`[data-channel-row="${channel}"]`)
      ?.scrollIntoView({ block: 'center', behavior: 'smooth' })
  })
})
const hasBaselineData = computed(
  () =>
    baseline.data.value !== null &&
    centsFromDecimalString(baseline.data.value.totalDailyBudget) > 0,
)

// --- Slider state (integer cents) -----------------------------------
const allocations = ref<Record<string, number>>({})
const allowTotalChange = ref(false)
const projection = ref<SimulationProjectDto | null>(null)
const projecting = ref(false)
const projectError = ref<string | null>(null)
let projectSequence = 0
let debounceTimer: ReturnType<typeof setTimeout> | null = null

const hardMaxCents = computed<Record<string, number>>(() => {
  const map: Record<string, number> = {}
  for (const channel of channels.value) {
    map[channel.channel] = centsFromDecimalString(channel.hardMaxDailySpend)
  }
  return map
})

const totalCents = computed(() =>
  Object.values(allocations.value).reduce((sum, v) => sum + v, 0),
)

function resetAllocations(): void {
  const next: Record<string, number> = {}
  for (const channel of channels.value) {
    next[channel.channel] = centsFromDecimalString(channel.currentDailySpend)
  }
  allocations.value = next
}

watch(
  () => baseline.data.value,
  (data) => {
    if (!data) return
    resetAllocations()
    projection.value = null
    if (hasBaselineData.value) scheduleProject('custom')
  },
)

async function runProject(mode: 'custom' | 'optimize'): Promise<void> {
  if (!hasBaselineData.value) return
  const sequence = ++projectSequence
  const epoch = auth.orgEpoch
  projecting.value = true
  projectError.value = null
  try {
    const body = simulationProjectRequest(
      days.value,
      mode,
      decimalStringFromCents(totalCents.value),
      mode === 'custom'
        ? channels.value.map((channel) => ({
            channel: channel.channel,
            dailySpend: decimalStringFromCents(
              allocations.value[channel.channel] ?? 0,
            ),
          }))
        : undefined,
    )
    const result = await apiRequest<SimulationProjectDto>(
      '/simulations/project',
      { method: 'POST', body },
    )
    // Drop superseded / cross-org responses.
    if (sequence !== projectSequence || epoch !== auth.orgEpoch) return
    projection.value = result
    if (mode === 'optimize') {
      const next: Record<string, number> = {}
      for (const channel of result.channels) {
        next[channel.channel] = centsFromDecimalString(channel.dailySpend)
      }
      allocations.value = next
    }
  } catch (e) {
    if (sequence !== projectSequence || epoch !== auth.orgEpoch) return
    projectError.value =
      e instanceof ApiProblem
        ? (e.detail ?? e.message)
        : 'Projection failed. Try again.'
  } finally {
    if (sequence === projectSequence) projecting.value = false
  }
}

function scheduleProject(mode: 'custom' | 'optimize' = 'custom'): void {
  if (debounceTimer) clearTimeout(debounceTimer)
  debounceTimer = setTimeout(() => void runProject(mode), 250)
}

onBeforeUnmount(() => {
  if (debounceTimer) clearTimeout(debounceTimer)
  projectSequence++
})

function onSlider(channel: string, event: Event): void {
  const target = Number.parseInt(
    (event.target as HTMLInputElement).value,
    10,
  )
  if (Number.isNaN(target)) return
  if (allowTotalChange.value) {
    allocations.value = {
      ...allocations.value,
      [channel]: Math.max(
        0,
        Math.min(target, hardMaxCents.value[channel] ?? target),
      ),
    }
  } else {
    allocations.value = redistributeTotalLock(
      allocations.value,
      hardMaxCents.value,
      channel,
      target,
    )
  }
  scheduleProject('custom')
}

function onAmountInput(channel: string, event: Event): void {
  const raw = (event.target as HTMLInputElement).value.trim()
  if (!/^\d+(\.\d{1,2})?$/.test(raw)) return
  onSlider(channel, {
    target: { value: String(centsFromDecimalString(raw as DecimalString)) },
  } as unknown as Event)
}

function applyOptimal(): void {
  scheduleProject('optimize')
}

function reset(): void {
  resetAllocations()
  scheduleProject('custom')
}

const projectedByChannel = computed(() => {
  const map = new Map<string, SimulationProjectDto['channels'][number]>()
  for (const channel of projection.value?.channels ?? []) {
    map.set(channel.channel, channel)
  }
  return map
})

const allWarnings = computed(() => {
  const codes = new Set<string>(baseline.data.value?.warnings ?? [])
  for (const code of projection.value?.warnings ?? []) codes.add(code)
  return [...codes]
})

// --- Scenarios --------------------------------------------------------
const scenarios = useFetch<PagedResponse<ScenarioListItemDto>>(
  () => '/simulations/scenarios?page=1&pageSize=20',
)
const scenarioName = ref('')
const saving = ref(false)
const scenarioError = ref<string | null>(null)
const decidingId = ref<string | null>(null)

async function saveScenario(): Promise<void> {
  if (saving.value || !hasBaselineData.value) return
  saving.value = true
  scenarioError.value = null
  try {
    await apiRequest('/simulations/scenarios', {
      method: 'POST',
      body: simulationSaveScenarioRequest(
        scenarioName.value.trim() || 'Untitled scenario',
        days.value,
        decimalStringFromCents(totalCents.value),
        channels.value.map((channel) => ({
          channel: channel.channel,
          dailySpend: decimalStringFromCents(
            allocations.value[channel.channel] ?? 0,
          ),
        })),
      ),
    })
    scenarioName.value = ''
    await scenarios.reload()
  } catch (e) {
    scenarioError.value =
      e instanceof ApiProblem
        ? (e.detail ?? e.message)
        : 'Could not save the scenario.'
  } finally {
    saving.value = false
  }
}

async function decide(
  scenario: ScenarioListItemDto,
  action: 'accept' | 'reject',
): Promise<void> {
  if (decidingId.value) return
  decidingId.value = scenario.id
  scenarioError.value = null
  try {
    await apiRequest(`/simulations/scenarios/${scenario.id}/${action}`, {
      method: 'POST',
      body: {},
    })
    await scenarios.reload()
  } catch (e) {
    scenarioError.value =
      e instanceof ApiProblem
        ? (e.detail ?? e.message)
        : 'Could not record the decision.'
  } finally {
    decidingId.value = null
  }
}

function confidenceClass(confidence: string): string {
  return `confidence ${confidence}`
}
</script>

<template>
  <PageHeader
    title="Budget simulator"
    subtitle="What-if daily budget splits, fitted from your own channel history"
  />

  <div class="controls">
    <label>
      History window
      <select
        :value="days"
        aria-label="History window in days"
        @change="setDays(Number.parseInt(($event.target as HTMLSelectElement).value, 10))"
      >
        <option v-for="option in SIM_WINDOWS" :key="option" :value="option">
          Last {{ option }} days
        </option>
      </select>
    </label>
    <span v-if="baseline.data.value" class="muted">
      {{ baseline.data.value.from }} to {{ baseline.data.value.to }} ·
      model {{ baseline.data.value.modelVersion }}
    </span>
  </div>

  <LoadingSkeleton v-if="baseline.loading.value" :rows="6" />
  <ErrorState
    v-else-if="baseline.error.value"
    :problem="baseline.error.value"
    @retry="baseline.reload"
  />
  <EmptyState
    v-else-if="baseline.data.value && channels.length === 0"
    title="No ad accounts connected"
    message="Connect a Google, Meta, or Amazon account and sync it — the simulator fits curves from synced daily history."
  />
  <EmptyState
    v-else-if="baseline.data.value && !hasBaselineData"
    title="No spend history yet"
    message="Connected accounts have no synced spend in this window, so there is nothing to fit. Sync an account, then come back."
  />

  <template v-else-if="baseline.data.value">
    <p v-if="baseline.data.value.isStale" class="card stale" role="status">
      Data may be stale — last sync
      {{ baseline.data.value.lastSyncUtc ?? 'never' }}. Projections use
      the history available.
    </p>

    <section class="kpi-grid" aria-label="Baseline versus projected">
      <div class="card kpi">
        <h3>Daily budget</h3>
        <p class="value">
          {{ formatMoney(decimalStringFromCents(totalCents), currency) }}
        </p>
        <p class="muted">
          current
          {{ formatMoney(baseline.data.value.totalDailyBudget, currency) }}
        </p>
      </div>
      <div class="card kpi">
        <h3>Projected daily revenue</h3>
        <p class="value">
          {{
            projection
              ? formatMoney(projection.projected.dailyRevenue, currency)
              : '—'
          }}
        </p>
        <p v-if="projection" class="muted">
          range
          {{ formatMoney(projection.projected.impactLowDailyRevenue, currency) }}
          –
          {{ formatMoney(projection.projected.impactHighDailyRevenue, currency) }}
          · Δ vs model at current split
          {{ formatMoney(projection.delta.dailyRevenue, currency) }}
          <template v-if="projection.delta.dailyRevenuePct">
            ({{ formatDecimal(projection.delta.dailyRevenuePct) }}%)
          </template>
        </p>
        <p v-else class="muted">Move a slider or apply the optimal split.</p>
      </div>
      <div class="card kpi">
        <h3>Blended ROAS</h3>
        <p class="value">
          {{ projection ? formatRoas(projection.projected.blendedRoas) : '—' }}
        </p>
        <p v-if="projection" class="muted">
          baseline {{ formatRoas(projection.baseline.blendedRoas) }} ·
          conversions
          {{ formatDecimal(projection.projected.dailyConversions) }}/day
        </p>
      </div>
    </section>

    <p v-if="projecting" class="muted updating" role="status">
      Projecting…
    </p>
    <p v-if="projectError" class="card error" role="alert">
      {{ projectError }}
    </p>

    <section class="card" aria-label="Channel allocations">
      <div class="section-head">
        <h2>Daily spend by channel</h2>
        <div class="actions">
          <label class="toggle">
            <input v-model="allowTotalChange" type="checkbox" />
            Allow total to change
          </label>
          <button type="button" class="btn" @click="reset">Reset</button>
          <button
            type="button"
            class="btn primary"
            data-testid="apply-optimal"
            @click="applyOptimal"
          >
            Apply optimal split
          </button>
        </div>
      </div>

      <div
        v-for="channel in channels"
        :key="channel.channel"
        class="channel-row"
        :class="{ 'focused-channel': channel.channel === focusChannel }"
        :data-channel-row="channel.channel"
      >
        <div class="channel-head">
          <span
            class="dot"
            :style="{ background: channelColor(channel.channel) }"
            aria-hidden="true"
          ></span>
          <strong>{{ channelLabel(channel.channel) }}</strong>
          <span v-if="channel.channel === focusChannel" class="focus-badge">
            From alert
          </span>
          <span :class="confidenceClass(channel.confidence)">
            {{ channel.confidence }} confidence
          </span>
          <span class="muted">
            current
            {{ formatMoney(channel.currentDailySpend, currency) }}/day ·
            ROAS {{ formatRoas(channel.currentRoas) }} · recommended
            {{ formatMoney(channel.recommendedMinDailySpend, currency) }}–{{
              formatMoney(channel.recommendedMaxDailySpend, currency)
            }}
          </span>
        </div>
        <div class="slider-line">
          <input
            type="range"
            min="0"
            :max="hardMaxCents[channel.channel] ?? 0"
            step="100"
            :value="allocations[channel.channel] ?? 0"
            :disabled="channel.confidence === 'low' && centsFromDecimalString(channel.currentDailySpend) === 0"
            :aria-label="`${channelLabel(channel.channel)} daily spend`"
            :data-testid="`slider-${channel.channel}`"
            @input="onSlider(channel.channel, $event)"
          />
          <input
            type="text"
            inputmode="decimal"
            :value="decimalStringFromCents(allocations[channel.channel] ?? 0)"
            :aria-label="`${channelLabel(channel.channel)} daily spend amount`"
            @change="onAmountInput(channel.channel, $event)"
          />
        </div>
        <p
          v-if="projectedByChannel.get(channel.channel)"
          class="muted projected-line"
        >
          Projected revenue
          {{
            formatMoney(
              projectedByChannel.get(channel.channel)!.projectedRevenue,
              currency,
            )
          }}/day · marginal ROAS
          {{
            formatRoas(projectedByChannel.get(channel.channel)!.marginalRoas)
          }}
          <template
            v-for="reason in projectedByChannel.get(channel.channel)!.reasons"
            :key="reason"
          >
            · {{ reasonCopy(reason) }}
          </template>
        </p>
        <ul v-if="channel.warnings.length" class="warnings">
          <li v-for="code in channel.warnings" :key="code">
            {{ warningCopy(code) }}
          </li>
        </ul>
        <ul
          v-if="projectedByChannel.get(channel.channel)?.warnings.length"
          class="warnings"
        >
          <li
            v-for="code in projectedByChannel.get(channel.channel)!.warnings"
            :key="code"
          >
            {{ warningCopy(code) }}
          </li>
        </ul>
      </div>

      <ul v-if="allWarnings.length" class="warnings global">
        <li v-for="code in allWarnings" :key="code">
          {{ warningCopy(code) }}
        </li>
      </ul>
      <p class="muted fineprint">
        Estimates from a fitted response curve over the selected window —
        not a guarantee. Low-confidence channels are never increased by
        the optimizer.
      </p>
    </section>

    <section v-if="projection" class="card" aria-label="Comparison chart">
      <h2>Current vs projected daily revenue</h2>
      <SimulatorChart
        :channels="channels.map((c) => c.channel)"
        :current-revenue="channels.map((c) => c.currentDailyRevenue)"
        :projected-revenue="
          channels.map(
            (c) =>
              projectedByChannel.get(c.channel)?.projectedRevenue ??
              ('0.00' as DecimalString),
          )
        "
        :currency="currency"
      />
    </section>

    <section class="card" aria-label="Saved scenarios">
      <h2>Saved scenarios</h2>
      <div v-if="canSave" class="save-line">
        <input
          v-model="scenarioName"
          type="text"
          maxlength="120"
          placeholder="Scenario name"
          aria-label="Scenario name"
        />
        <button
          type="button"
          class="btn primary"
          :disabled="saving"
          @click="saveScenario"
        >
          {{ saving ? 'Saving…' : 'Save current split' }}
        </button>
      </div>
      <p v-else class="muted">
        Your role can explore projections; saving scenarios needs the
        Analyst role or above.
      </p>
      <p v-if="scenarioError" class="error" role="alert">
        {{ scenarioError }}
      </p>
      <LoadingSkeleton v-if="scenarios.loading.value" :rows="3" />
      <p
        v-else-if="scenarios.data.value && scenarios.data.value.items.length === 0"
        class="muted"
      >
        No scenarios saved yet.
      </p>
      <div v-else-if="scenarios.data.value" class="table-scroll">
        <table>
          <thead>
            <tr>
              <th scope="col">Name</th>
              <th scope="col">Status</th>
              <th scope="col">Mode</th>
              <th scope="col">Daily budget</th>
              <th scope="col">Window</th>
              <th scope="col">Saved by</th>
              <th scope="col">Decision</th>
            </tr>
          </thead>
          <tbody>
            <tr v-for="scenario in scenarios.data.value.items" :key="scenario.id">
              <td>{{ scenario.name }}</td>
              <td>{{ scenario.status }}</td>
              <td>{{ scenario.mode }}</td>
              <td>
                {{ formatMoneyOrDash(scenario.totalDailyBudget, scenario.currency) }}
              </td>
              <td>{{ scenario.windowDays }}d</td>
              <td>{{ scenario.createdByName }}</td>
              <td>
                <template v-if="canSave && scenario.status === 'Saved'">
                  <button
                    type="button"
                    class="btn"
                    :disabled="decidingId === scenario.id"
                    @click="decide(scenario, 'accept')"
                  >
                    Accept
                  </button>
                  <button
                    type="button"
                    class="btn"
                    :disabled="decidingId === scenario.id"
                    @click="decide(scenario, 'reject')"
                  >
                    Reject
                  </button>
                </template>
                <span v-else class="muted">—</span>
              </td>
            </tr>
          </tbody>
        </table>
      </div>
    </section>
  </template>
</template>

<style scoped>
.controls {
  display: flex;
  flex-wrap: wrap;
  gap: 16px;
  align-items: center;
  margin-bottom: 16px;
}
.controls select {
  margin-left: 6px;
  padding: 7px 9px;
  border: 1px solid var(--border);
  border-radius: var(--radius);
  background: var(--surface);
  color: var(--text);
  font: inherit;
}
.kpi-grid {
  display: grid;
  grid-template-columns: repeat(auto-fit, minmax(220px, 1fr));
  gap: 16px;
  margin-bottom: 16px;
}
.kpi {
  padding: 18px 20px;
}
.kpi h3 {
  margin: 0 0 6px;
  font-size: 13px;
  text-transform: uppercase;
  letter-spacing: 0.04em;
  color: var(--muted);
}
.value {
  margin: 0;
  font-size: 28px;
  font-weight: 700;
  overflow-wrap: anywhere;
}
section.card {
  margin-bottom: 16px;
}
section.card h2 {
  margin-top: 0;
}
.stale {
  background: var(--surface-2);
  border: 1px solid var(--border);
}
.error {
  color: var(--danger, #b91c1c);
}
.updating {
  margin: -8px 0 12px;
  font-size: 13px;
}
.section-head {
  display: flex;
  flex-wrap: wrap;
  gap: 12px;
  align-items: center;
  justify-content: space-between;
}
.actions {
  display: flex;
  flex-wrap: wrap;
  gap: 10px;
  align-items: center;
}
.channel-row {
  padding: 14px 0;
  border-top: 1px solid var(--border);
}
.channel-head {
  display: flex;
  flex-wrap: wrap;
  gap: 10px;
  align-items: center;
}
.dot {
  width: 10px;
  height: 10px;
  border-radius: 50%;
  display: inline-block;
}
.confidence {
  font-size: 12px;
  padding: 2px 8px;
  border-radius: 999px;
  border: 1px solid var(--border);
  text-transform: capitalize;
}
.confidence.high {
  color: var(--success, #15803d);
}
.confidence.medium {
  color: var(--warning, #b45309);
}
.confidence.low {
  color: var(--danger, #b91c1c);
}
.slider-line {
  display: flex;
  gap: 14px;
  align-items: center;
  margin-top: 10px;
}
.slider-line input[type='range'] {
  flex: 1;
}
.slider-line input[type='text'] {
  width: 130px;
  padding: 7px 9px;
  border: 1px solid var(--border);
  border-radius: var(--radius);
  background: var(--surface);
  color: var(--text);
  font: inherit;
  text-align: right;
}
.projected-line {
  margin: 8px 0 0;
  font-size: 13px;
}
.warnings {
  margin: 8px 0 0;
  padding-left: 18px;
  font-size: 13px;
  color: var(--warning, #b45309);
}
.warnings.global {
  margin-top: 16px;
}
.fineprint {
  font-size: 12px;
  margin-bottom: 0;
}
.save-line {
  display: flex;
  flex-wrap: wrap;
  gap: 10px;
  margin-bottom: 12px;
}
.save-line input {
  flex: 1;
  min-width: 200px;
  padding: 7px 9px;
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
th:first-child,
td:first-child {
  text-align: left;
}
.channel-row.focused-channel {
  outline: 2px solid var(--accent);
  outline-offset: -2px;
  border-radius: 8px;
  padding-left: 10px;
  padding-right: 10px;
}
.focus-badge {
  font-size: 11px;
  font-weight: 700;
  border-radius: 999px;
  padding: 1px 8px;
  background: var(--surface-2);
  border: 1px solid var(--border);
}
</style>
