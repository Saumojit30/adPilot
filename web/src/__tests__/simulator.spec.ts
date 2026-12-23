import { describe, expect, it } from 'vitest'
import type { DecimalString } from '../api/types'
import {
  centsFromDecimalString,
  decimalStringFromCents,
  reasonCopy,
  redistributeTotalLock,
  simChannelFromQuery,
  simWindowFromQuery,
  simulatorRouteForChannel,
  simulationProjectRequest,
  simulationSaveScenarioRequest,
  warningCopy,
} from '../lib/simulator'

// T16 simulator client logic (design §8): integer-cent slider
// state from decimal strings, total-lock redistribution preserves
// the total exactly, warning/reason copy, URL window correction.

const d = (value: string) => value as DecimalString

describe('cents conversion', () => {
  it('parses decimal strings to exact integer cents', () => {
    expect(centsFromDecimalString(d('2440.19'))).toBe(244019)
    expect(centsFromDecimalString(d('0.00'))).toBe(0)
    expect(centsFromDecimalString(d('1000'))).toBe(100000)
    expect(centsFromDecimalString(d('0.1'))).toBe(10)
    expect(centsFromDecimalString(d('-12.34'))).toBe(-1234)
  })

  it('rounds half-up beyond 2dp by string digit', () => {
    expect(centsFromDecimalString(d('1.005'))).toBe(101)
    expect(centsFromDecimalString(d('1.004'))).toBe(100)
  })

  it('formats cents back to exact decimal strings', () => {
    expect(decimalStringFromCents(244019)).toBe('2440.19')
    expect(decimalStringFromCents(0)).toBe('0.00')
    expect(decimalStringFromCents(5)).toBe('0.05')
    expect(decimalStringFromCents(-1234)).toBe('-12.34')
  })
})

describe('redistributeTotalLock', () => {
  const hardMax = { google: 732057, meta: 505614 }

  it('preserves the total exactly when one slider moves', () => {
    const next = redistributeTotalLock(
      { google: 244019, meta: 168538 },
      hardMax,
      'google',
      300000,
    )
    expect(next.google).toBe(300000)
    expect((next.google ?? 0) + (next.meta ?? 0)).toBe(412557)
  })

  it('clamps to hard max and keeps the total', () => {
    const next = redistributeTotalLock(
      { google: 244019, meta: 168538 },
      hardMax,
      'meta',
      999999999,
    )
    expect(next.meta).toBeLessThanOrEqual(hardMax.meta)
    expect((next.google ?? 0) + (next.meta ?? 0)).toBe(412557)
  })

  it('redistributes proportionally across three channels', () => {
    const next = redistributeTotalLock(
      { google: 100000, meta: 50000, amazon: 50000 },
      { google: 300000, meta: 150000, amazon: 150000 },
      'google',
      150000,
    )
    expect(next.google).toBe(150000)
    expect(next.meta).toBe(25000)
    expect(next.amazon).toBe(25000)
    const total = Object.values(next).reduce((sum, v) => sum + v, 0)
    expect(total).toBe(200000)
  })

  it('never goes negative', () => {
    const next = redistributeTotalLock(
      { google: 1000, meta: 1000 },
      { google: 3000, meta: 3000 },
      'google',
      2000,
    )
    expect(next.meta).toBe(0)
    expect(next.google).toBe(2000)
  })
})

describe('request payloads (API contract)', () => {
  // CI 51224370437: UI sent `days`, strict API rejected it 400.
  // Contract field is windowDays; only baseline GET query is days.
  it('project body sends windowDays, never days', () => {
    const body = simulationProjectRequest(60, 'optimize', d('4200.18'))
    expect(body).toEqual({
      windowDays: 60,
      mode: 'optimize',
      totalDailyBudget: '4200.18',
    })
    expect(body).not.toHaveProperty('days')
    const custom = simulationProjectRequest(30, 'custom', d('100.00'), [
      { channel: 'google', dailySpend: d('100.00') },
    ])
    expect(custom.windowDays).toBe(30)
    expect(custom.allocations).toHaveLength(1)
    expect(custom).not.toHaveProperty('days')
  })

  it('save-scenario body sends windowDays, never days', () => {
    const body = simulationSaveScenarioRequest('Plan', 90, d('100.00'), [
      { channel: 'meta', dailySpend: d('100.00') },
    ])
    expect(body.windowDays).toBe(90)
    expect(body).not.toHaveProperty('days')
  })
})

describe('window query + copy', () => {
  it('accepts 30/60/90 and corrects anything else', () => {
    expect(simWindowFromQuery({})).toEqual({ days: 30, corrected: false })
    expect(simWindowFromQuery({ days: '60' })).toEqual({
      days: 60,
      corrected: false,
    })
    expect(simWindowFromQuery({ days: '45' })).toEqual({
      days: 30,
      corrected: true,
    })
    expect(simWindowFromQuery({ days: 'abc' })).toEqual({
      days: 30,
      corrected: true,
    })
  })

  it('maps warning and reason codes to plain language', () => {
    expect(warningCopy('saturation_not_observed')).toContain(
      'no diminishing returns',
    )
    expect(warningCopy('low_confidence')).toContain('Low confidence')
    expect(warningCopy('unknown_code')).toBe('unknown_code')
    expect(reasonCopy('highest_marginal_return')).toBe(
      'Highest marginal return',
    )
  })
})

describe('alert deep link (wrap-up)', () => {
  it('builds simulator route with windowDays and channel', () => {
    expect(simulatorRouteForChannel('google')).toEqual({
      path: '/simulator',
      query: { windowDays: '30', channel: 'google' },
    })
    expect(simulatorRouteForChannel('meta', 60).query).toEqual({
      windowDays: '60',
      channel: 'meta',
    })
  })

  it('parses windowDays alias and channel, ignores malformed', () => {
    expect(simWindowFromQuery({ windowDays: '60' })).toEqual({
      days: 60,
      corrected: false,
    })
    expect(simWindowFromQuery({ windowDays: '45' })).toEqual({
      days: 30,
      corrected: true,
    })
    expect(simChannelFromQuery({ channel: 'Google' })).toBe('google')
    expect(simChannelFromQuery({})).toBeNull()
    expect(simChannelFromQuery({ channel: 'a b;drop' })).toBeNull()
    expect(simChannelFromQuery({ channel: ['google'] })).toBeNull()
  })
})
