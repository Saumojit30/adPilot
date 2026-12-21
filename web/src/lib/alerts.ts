import type { DecimalString } from '../api/types'
import { formatDecimal, formatMoneyOrDash, formatRatioPercent } from './format'

// Pure alert presentation logic (T11 design §3–§5): URL filter
// parsing with invalid fallback, per-metric value formatting from
// decimal strings, lifecycle action availability mirroring the T10
// state machine, and snooze preset math. No anomaly computation —
// observed/expected/explanation render from API values only.

export const ALERT_STATUSES = ['Open', 'Acknowledged', 'Snoozed', 'Dismissed'] as const
export type AlertStatusFilter = (typeof ALERT_STATUSES)[number] | 'All'

export const ALERT_SEVERITIES = ['High', 'Medium'] as const
export type AlertSeverityFilter = (typeof ALERT_SEVERITIES)[number] | 'All'

/** Snooze presets (decision 2), within the API 90-day cap. */
export const SNOOZE_PRESETS_DAYS = [1, 3, 7, 30] as const

export interface AlertQueryState {
  status: AlertStatusFilter
  severity: AlertSeverityFilter
  page: number
  /** True when the URL carried an invalid value needing correction. */
  corrected: boolean
}

function singleValue(value: unknown): string | undefined {
  return typeof value === 'string' && value !== '' ? value : undefined
}

/**
 * Parse ?status=&severity=&page= (decision 3: default status=Open,
 * severity=All, page=1). Invalid values fall back to defaults and
 * flag correction so the URL is rewritten — never a broken page.
 */
export function alertQueryFromQuery(query: Record<string, unknown>): AlertQueryState {
  let corrected = false

  const rawStatus = singleValue(query.status)
  let status: AlertStatusFilter = 'Open'
  if (rawStatus !== undefined) {
    if (rawStatus === 'All' || (ALERT_STATUSES as readonly string[]).includes(rawStatus)) {
      status = rawStatus as AlertStatusFilter
    } else {
      corrected = true
    }
  }

  const rawSeverity = singleValue(query.severity)
  let severity: AlertSeverityFilter = 'All'
  if (rawSeverity !== undefined) {
    if (rawSeverity === 'All' || (ALERT_SEVERITIES as readonly string[]).includes(rawSeverity)) {
      severity = rawSeverity as AlertSeverityFilter
    } else {
      corrected = true
    }
  }

  const rawPage = singleValue(query.page)
  let page = 1
  if (rawPage !== undefined) {
    const parsed = Number.parseInt(rawPage, 10)
    if (Number.isInteger(parsed) && parsed >= 1 && String(parsed) === rawPage) {
      page = parsed
    } else {
      corrected = true
    }
  }

  return { status, severity, page, corrected }
}

export function metricLabel(metric: string): string {
  switch (metric.toLowerCase()) {
    case 'spend':
      return 'Spend'
    case 'ctr':
      return 'CTR'
    case 'conversions':
      return 'Conversions'
    default:
      return metric
  }
}

/**
 * Observed/expected per metric (design §5): spend money in the org
 * reporting currency (plain grouped decimal until the currency fetch
 * lands), CTR fraction as percent, conversions grouped decimal,
 * unknown metric raw string. String math only throughout.
 */
export function formatAlertValue(metric: string, value: DecimalString, currency: string): string {
  switch (metric.toLowerCase()) {
    case 'spend':
      return currency ? formatMoneyOrDash(value, currency) : formatDecimal(value)
    case 'ctr':
      return formatRatioPercent(value)
    case 'conversions':
      return formatDecimal(value)
    default:
      return value
  }
}

export interface AlertActions {
  acknowledge: boolean
  snooze: boolean
  dismiss: boolean
}

/** Availability matrix mirroring the T10 state machine (design §4). */
export function availableActions(status: string): AlertActions {
  return {
    acknowledge: status === 'Open' || status === 'Snoozed',
    snooze: status === 'Open' || status === 'Acknowledged',
    dismiss: status !== 'Dismissed',
  }
}

/** snoozeUntilUtc for a preset: now + days, UTC ISO (server validates). */
export function snoozeUntilIso(days: number, now = new Date()): string {
  return new Date(now.getTime() + days * 24 * 60 * 60 * 1000).toISOString()
}
