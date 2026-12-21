<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import type { DecimalString } from '../api/types'
import { decimalToChartNumber } from '../lib/chartNumbers'
import { channelColor, channelLabel, formatCompact } from '../lib/format'
import { formatMoney } from '../lib/money'

// Grouped current-vs-projected revenue bars (T16 design §8).
// ECharts modular lazy chunk (T9 pattern); geometry numbers come
// from the single sanctioned conversion, tooltips and the data
// table format the exact API decimal strings. Falls back to the
// table if chart init fails.
const props = defineProps<{
  channels: string[]
  currentRevenue: DecimalString[]
  projectedRevenue: DecimalString[]
  currency: string
}>()

const host = ref<HTMLDivElement | null>(null)
const showTable = ref(false)
const chartFailed = ref(false)

interface ChartInstance {
  setOption: (option: Record<string, unknown>) => void
  resize: () => void
  dispose: () => void
}
let chart: ChartInstance | null = null
let resizeObserver: ResizeObserver | null = null

const rows = computed(() =>
  props.channels.map((channel, i) => ({
    channel,
    label: channelLabel(channel),
    current: props.currentRevenue[i] ?? ('0.00' as DecimalString),
    projected: props.projectedRevenue[i] ?? ('0.00' as DecimalString),
  })),
)

function cssVar(name: string): string {
  return getComputedStyle(document.documentElement).getPropertyValue(name).trim()
}

function buildOption(): Record<string, unknown> {
  const reducedMotion = window.matchMedia('(prefers-reduced-motion: reduce)').matches
  return {
    animation: !reducedMotion,
    tooltip: {
      trigger: 'axis',
      // Exact strings by index, never the geometry float.
      formatter: (params: Array<{ seriesIndex: number; dataIndex: number; marker: string }>) => {
        const first = params[0]
        if (!first) return ''
        const row = rows.value[first.dataIndex]
        if (!row) return ''
        const lines = params.map((p) => {
          const name = p.seriesIndex === 0 ? 'Current' : 'Projected'
          const exact = p.seriesIndex === 0 ? row.current : row.projected
          return `${p.marker} ${name}: <b>${formatMoney(exact, props.currency)}</b>`
        })
        return [row.label, ...lines].join('<br/>')
      },
    },
    legend: { top: 0, textStyle: { color: cssVar('--text') } },
    grid: { left: 8, right: 16, top: 36, bottom: 8, containLabel: true },
    xAxis: {
      type: 'category',
      data: rows.value.map((r) => r.label),
      axisLabel: { color: cssVar('--muted') },
    },
    yAxis: {
      type: 'value',
      axisLabel: {
        color: cssVar('--muted'),
        formatter: (value: number) =>
          formatCompact(String(Math.round(value)) as DecimalString),
      },
      splitLine: { lineStyle: { color: cssVar('--border') } },
    },
    series: [
      {
        name: 'Current revenue',
        type: 'bar',
        data: rows.value.map((r) => decimalToChartNumber(r.current)),
        itemStyle: { color: cssVar('--muted') },
      },
      {
        name: 'Projected revenue',
        type: 'bar',
        data: rows.value.map((r, i) => ({
          value: decimalToChartNumber(r.projected),
          itemStyle: { color: channelColor(props.channels[i] ?? '') },
        })),
      },
    ],
  }
}

async function render(): Promise<void> {
  if (!host.value || showTable.value) return
  try {
    const echarts = await import('echarts/core')
    const { BarChart } = await import('echarts/charts')
    const { GridComponent, LegendComponent, TooltipComponent } =
      await import('echarts/components')
    const { CanvasRenderer } = await import('echarts/renderers')
    echarts.use([BarChart, GridComponent, LegendComponent, TooltipComponent, CanvasRenderer])
    chart ??= echarts.init(host.value) as unknown as ChartInstance
    chart.setOption(buildOption())
  } catch {
    chartFailed.value = true
    showTable.value = true
  }
}

onMounted(() => {
  void render()
  if (host.value) {
    resizeObserver = new ResizeObserver(() => chart?.resize())
    resizeObserver.observe(host.value)
  }
})
watch(
  () => [props.channels, props.currentRevenue, props.projectedRevenue],
  () => void render(),
  { deep: true },
)
onBeforeUnmount(() => {
  resizeObserver?.disconnect()
  chart?.dispose()
  chart = null
})
</script>

<template>
  <div>
    <div class="chart-head">
      <button type="button" class="link" @click="showTable = !showTable">
        {{ showTable ? 'Show chart' : 'Show data table' }}
      </button>
    </div>
    <div
      v-show="!showTable"
      ref="host"
      class="chart"
      role="img"
      aria-label="Current versus projected daily revenue by channel"
    ></div>
    <div v-if="showTable" class="table-scroll">
      <table>
        <caption>
          Current versus projected daily revenue by channel
        </caption>
        <thead>
          <tr>
            <th scope="col">Channel</th>
            <th scope="col">Current</th>
            <th scope="col">Projected</th>
          </tr>
        </thead>
        <tbody>
          <tr v-for="row in rows" :key="row.channel">
            <th scope="row">{{ row.label }}</th>
            <td>{{ formatMoney(row.current, currency) }}</td>
            <td>{{ formatMoney(row.projected, currency) }}</td>
          </tr>
        </tbody>
      </table>
    </div>
    <p v-if="chartFailed" class="muted">Chart unavailable — showing the data table.</p>
  </div>
</template>

<style scoped>
.chart {
  width: 100%;
  height: 300px;
}
.chart-head {
  display: flex;
  justify-content: flex-end;
}
.link {
  background: none;
  border: none;
  color: var(--accent);
  cursor: pointer;
  font: inherit;
  padding: 4px;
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
