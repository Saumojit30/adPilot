import type { DecimalString, TrendDto, TrendPointDto } from '../api/types'
import { decimalToChartNumber } from './chartNumbers'
import { channelColor, channelLabel, formatDecimal } from './format'

// Chart series construction (T9 design §4/§6). Pure and unit-tested:
// hasData=false becomes a null gap (absence, not zero), zero-with-data
// stays a real zero, and the exact display string travels alongside
// the geometry number so tooltips/tables never format a float.

export interface ChartPoint {
  date: string
  /** Geometry only; null renders a break in the line. */
  value: number | null
  /** Exact API value for tooltip/table; null when undefined ratio. */
  exact: DecimalString | number | null
  hasData: boolean
}

export interface ChartSeries {
  name: string
  color: string
  points: ChartPoint[]
  /** Second axis (campaign detail spend vs conversions). */
  axisIndex?: 0 | 1
}

function toPoint(point: TrendPointDto): ChartPoint {
  const exact = point.value
  let value: number | null = null
  if (point.hasData && exact !== null) {
    value = typeof exact === 'number' ? exact : decimalToChartNumber(exact)
  }
  return { date: point.date, value, exact, hasData: point.hasData }
}

export function trendToSeries(trend: TrendDto): ChartSeries[] {
  if (trend.series) {
    return trend.series.map((s) => ({
      name: channelLabel(s.channel),
      color: channelColor(s.channel),
      points: s.points.map(toPoint),
    }))
  }
  return [
    {
      name: 'Total',
      color: '#4f46e5',
      points: (trend.points ?? []).map(toPoint),
    },
  ]
}

/** Exact display for a point, formatted from the original string. */
export function pointDisplay(point: ChartPoint): string {
  if (!point.hasData) return 'No data'
  if (point.exact === null) return '—'
  return typeof point.exact === 'number'
    ? point.exact.toLocaleString('en-US')
    : formatDecimal(point.exact)
}
