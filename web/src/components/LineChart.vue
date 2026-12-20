<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { pointDisplay, type ChartPoint, type ChartSeries } from '../lib/chartData'
import { formatCompact } from '../lib/format'
import type { DecimalString } from '../api/types'

// ECharts line chart (decision 1: modular imports, lazy chunk via
// dynamic import so the shell bundle never carries it). Geometry
// numbers come from chartData (single sanctioned conversion);
// tooltips and the data-table fallback format the exact API string
// looked up by point index — never a float-derived figure (§4).
const props = defineProps<{
  series: ChartSeries[]
  label: string
  /** Exact-value formatter for tooltips/table (money etc.). */
  formatExact?: (point: ChartPoint, series: ChartSeries) => string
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
let themeObserver: MutationObserver | null = null

const dates = computed(() => props.series[0]?.points.map((p) => p.date) ?? [])

function exactText(point: ChartPoint, series?: ChartSeries): string {
  return props.formatExact && series ? props.formatExact(point, series) : pointDisplay(point)
}

function cssVar(name: string): string {
  return getComputedStyle(document.documentElement).getPropertyValue(name).trim()
}

function buildOption(): Record<string, unknown> {
  const reducedMotion = window.matchMedia('(prefers-reduced-motion: reduce)').matches
  const dualAxis = props.series.some((s) => s.axisIndex === 1)
  return {
    animation: !reducedMotion,
    color: props.series.map((s) => s.color),
    tooltip: {
      trigger: 'axis',
      // Exact strings by index, never the geometry float.
      formatter: (params: Array<{ seriesIndex: number; dataIndex: number; marker: string }>) => {
        const first = params[0]
        if (!first) return ''
        const date = dates.value[first.dataIndex] ?? ''
        const lines = params.map((p) => {
          const series = props.series[p.seriesIndex]
          const point = series?.points[p.dataIndex]
          return point ? `${p.marker} ${series.name}: <b>${exactText(point, series)}</b>` : ''
        })
        return [date, ...lines].join('<br/>')
      },
    },
    legend:
      props.series.length > 1 ? { top: 0, textStyle: { color: cssVar('--text') } } : undefined,
    grid: {
      left: 8,
      right: dualAxis ? 8 : 16,
      top: props.series.length > 1 ? 36 : 16,
      bottom: 8,
      containLabel: true,
    },
    xAxis: {
      type: 'category',
      data: dates.value,
      axisLabel: { color: cssVar('--muted') },
      axisLine: { lineStyle: { color: cssVar('--border') } },
    },
    yAxis: dualAxis
      ? [0, 1].map(() => ({
          type: 'value',
          axisLabel: {
            color: cssVar('--muted'),
            // Axis ticks are scale labels only, never exact amounts.
            formatter: (v: number) => formatCompact(String(v) as DecimalString),
          },
          splitLine: { lineStyle: { color: cssVar('--border') } },
        }))
      : {
          type: 'value',
          axisLabel: {
            color: cssVar('--muted'),
            formatter: (v: number) => formatCompact(String(v) as DecimalString),
          },
          splitLine: { lineStyle: { color: cssVar('--border') } },
        },
    series: props.series.map((s) => ({
      name: s.name,
      type: 'line',
      smooth: false,
      showSymbol: false,
      connectNulls: false, // hasData=false is a gap, not a zero dip
      yAxisIndex: s.axisIndex ?? 0,
      lineStyle: { width: 2, color: s.color },
      itemStyle: { color: s.color },
      data: s.points.map((p) => p.value),
    })),
  }
}

async function render() {
  if (!host.value) return
  try {
    const echarts = await import('echarts/core')
    const { LineChart } = await import('echarts/charts')
    const { GridComponent, LegendComponent, TooltipComponent } = await import('echarts/components')
    const { CanvasRenderer } = await import('echarts/renderers')
    echarts.use([LineChart, GridComponent, LegendComponent, TooltipComponent, CanvasRenderer])
    chart ??= echarts.init(host.value) as unknown as ChartInstance
    chart.setOption(buildOption())
    chartFailed.value = false
  } catch {
    // Canvas unavailable (e.g. test env): the data table is the
    // fallback rendering, shown automatically.
    chartFailed.value = true
    showTable.value = true
  }
}

onMounted(() => {
  void render()
  if (host.value && typeof ResizeObserver !== 'undefined') {
    resizeObserver = new ResizeObserver(() => chart?.resize())
    resizeObserver.observe(host.value)
  }
  // Re-render with token colours when the theme toggles.
  themeObserver = new MutationObserver(() => void render())
  themeObserver.observe(document.documentElement, {
    attributes: true,
    attributeFilter: ['data-theme'],
  })
})

watch(
  () => props.series,
  () => void render(),
  { deep: true },
)

onBeforeUnmount(() => {
  resizeObserver?.disconnect()
  themeObserver?.disconnect()
  chart?.dispose()
  chart = null
})
</script>

<template>
  <div class="chart-wrap">
    <div ref="host" class="chart" role="img" :aria-label="label" :hidden="chartFailed" />
    <button type="button" class="btn table-toggle" @click="showTable = !showTable">
      {{ showTable ? 'Hide data table' : 'Show data table' }}
    </button>
    <div v-if="showTable" class="table-scroll">
      <table>
        <caption class="muted">
          {{
            label
          }}
          — exact values
        </caption>
        <thead>
          <tr>
            <th scope="col">Date</th>
            <th v-for="s in series" :key="s.name" scope="col">{{ s.name }}</th>
          </tr>
        </thead>
        <tbody>
          <tr v-for="(date, i) in dates" :key="date">
            <th scope="row">{{ date }}</th>
            <td v-for="s in series" :key="s.name">
              {{ s.points[i] ? exactText(s.points[i], s) : '—' }}
            </td>
          </tr>
        </tbody>
      </table>
    </div>
  </div>
</template>

<style scoped>
.chart {
  width: 100%;
  height: 320px;
}
.table-toggle {
  margin-top: 8px;
  padding: 6px 12px;
  font-size: 13px;
}
.table-scroll {
  overflow-x: auto;
  margin-top: 12px;
  max-height: 320px;
  overflow-y: auto;
}
table {
  border-collapse: collapse;
  width: 100%;
  font-size: 14px;
}
th,
td {
  text-align: right;
  padding: 6px 10px;
  border-bottom: 1px solid var(--border);
  white-space: nowrap;
}
th:first-child,
td:first-child {
  text-align: left;
}
caption {
  text-align: left;
  padding-bottom: 8px;
}
</style>
