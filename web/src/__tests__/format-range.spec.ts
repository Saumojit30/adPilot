import { describe, expect, it } from 'vitest'
import type { DecimalString, TrendDto } from '../api/types'
import { trendToSeries } from '../lib/chartData'
import { decimalToChartNumber } from '../lib/chartNumbers'
import {
  changeDisplay,
  formatCompact,
  formatDecimal,
  formatPercent,
  formatRelativeTime,
  formatRoas,
} from '../lib/format'
import {
  isValidRange,
  matchingPreset,
  presetRange,
  rangeFromQuery,
  yesterdayUtc,
} from '../lib/range'
import { trendFixture, trendSplitFixture } from './analytics-fixtures'

const d = (v: string) => v as DecimalString

describe('formatting from decimal strings (no float math)', () => {
  it('groups, trims and dashes nulls', () => {
    expect(formatDecimal(d('1234567.5000'))).toBe('1,234,567.5')
    expect(formatDecimal(d('0'))).toBe('0')
    expect(formatDecimal(null)).toBe('—')
    expect(formatRoas(d('3.42'))).toBe('3.42×')
    expect(formatRoas(null)).toBe('—')
    expect(formatPercent(d('5.3333'))).toBe('5.3333%')
    expect(formatPercent(null)).toBe('—')
  })

  it('compacts by string math only', () => {
    expect(formatCompact(d('1234567.89'))).toBe('1.2M')
    expect(formatCompact(d('12345'))).toBe('12.3K')
    expect(formatCompact(d('1000000'))).toBe('1M')
    expect(formatCompact(d('999'))).toBe('999')
    expect(formatCompact(d('-2500000000'))).toBe('-2.5B')
  })

  it('change semantics: spend neutral, CPA up bad, ROAS up good', () => {
    expect(changeDisplay(8.49, 'spend')).toMatchObject({ direction: 'up', tone: 'neutral' })
    expect(changeDisplay(10.68, 'cpa')).toMatchObject({ direction: 'up', tone: 'negative' })
    expect(changeDisplay(-7.82, 'roas')).toMatchObject({ direction: 'down', tone: 'negative' })
    expect(changeDisplay(5, 'conversions')).toMatchObject({ tone: 'positive' })
    expect(changeDisplay(null, 'roas')).toEqual({
      direction: 'none',
      tone: 'neutral',
      label: '—',
    })
    expect(changeDisplay(0, 'spend').direction).toBe('flat')
  })

  it('relative time', () => {
    const now = new Date('2026-12-08T02:10:00Z')
    expect(formatRelativeTime('2026-12-08T01:45:00Z', now)).toBe('25m ago')
    expect(formatRelativeTime(null, now)).toBe('never')
  })
})

describe('range presets and URL state (decisions 2/3)', () => {
  const now = new Date('2026-12-08T02:10:00Z')

  it('presets end yesterday UTC', () => {
    expect(yesterdayUtc(now)).toBe('2026-12-07')
    expect(presetRange(7, now)).toEqual({ from: '2026-12-01', to: '2026-12-07' })
    expect(presetRange(30, now)).toEqual({ from: '2026-11-08', to: '2026-12-07' })
    expect(matchingPreset({ from: '2026-12-01', to: '2026-12-07' }, now)).toBe(7)
    expect(matchingPreset({ from: '2026-12-02', to: '2026-12-07' }, now)).toBeNull()
  })

  it('invalid query falls back to default with correction flag', () => {
    expect(rangeFromQuery({}, now)).toEqual({
      range: { from: '2026-11-08', to: '2026-12-07' },
      corrected: false,
    })
    expect(rangeFromQuery({ from: '2026-12-01', to: '2026-12-07' }, now).corrected).toBe(false)
    expect(rangeFromQuery({ from: 'junk', to: '2026-12-07' }, now).corrected).toBe(true)
    expect(rangeFromQuery({ from: '2026-12-01' }, now).corrected).toBe(true)
    expect(isValidRange({ from: '2026-02-31', to: '2026-03-01' })).toBe(false)
    expect(isValidRange({ from: '2025-01-01', to: '2026-12-31' })).toBe(false)
  })
})

describe('chart conversion point and gap semantics (design §4)', () => {
  it('decimalToChartNumber is the sanctioned conversion', () => {
    expect(decimalToChartNumber(d('412350.00'))).toBe(412350)
  })

  it('hasData=false is a null gap; zero-with-data is a real zero', () => {
    const [series] = trendToSeries(trendFixture as unknown as TrendDto)
    expect(series?.points.map((p) => p.value)).toEqual([100, 0, null, 150.5])
    expect(series?.points[2]?.hasData).toBe(false)
    expect(series?.points[1]?.hasData).toBe(true)
  })

  it('channel split sums to the ungrouped total per day (US-4)', () => {
    const series = trendToSeries(trendSplitFixture as unknown as TrendDto)
    const totals = [100, 100]
    for (let day = 0; day < totals.length; day++) {
      const sum = series.reduce((acc, s) => acc + (s.points[day]?.value ?? 0), 0)
      expect(sum).toBe(totals[day])
    }
  })
})
