import type { DecimalString } from '../api/types'
import { formatMoney } from './money'

// Display formatting from decimal strings (T9 design §5). No float
// math anywhere: grouping/trimming/compaction are string operations,
// ratios render from API values only, null renders an em dash.

export const NULL_DISPLAY = '—'

function groupInteger(intPart: string): string {
  return intPart.replace(/\B(?=(\d{3})+(?!\d))/g, ',')
}

/** Grouped decimal, fraction as supplied (trailing zeros trimmed). */
export function formatDecimal(value: DecimalString | null | undefined): string {
  if (value === null || value === undefined) return NULL_DISPLAY
  const negative = value.startsWith('-')
  const unsigned = negative ? value.slice(1) : value
  const [intPart = '0', fracRaw = ''] = unsigned.split('.')
  const frac = fracRaw.replace(/0+$/, '')
  return `${negative ? '-' : ''}${groupInteger(intPart)}${frac ? `.${frac}` : ''}`
}

export function formatMoneyOrDash(
  value: DecimalString | null | undefined,
  currency: string,
): string {
  if (value === null || value === undefined) return NULL_DISPLAY
  return formatMoney(value, currency)
}

/** ROAS as a multiple: "3.42×"; null (div-zero) is an em dash. */
export function formatRoas(value: DecimalString | null | undefined): string {
  if (value === null || value === undefined) return NULL_DISPLAY
  return `${formatDecimal(value)}×`
}

/** Percent-valued ratio (ctrPct/cvrPct are already percents, T7). */
export function formatPercent(value: DecimalString | null | undefined): string {
  if (value === null || value === undefined) return NULL_DISPLAY
  return `${formatDecimal(value)}%`
}

/**
 * Compact axis/KPI label from a decimal string, string math only:
 * 1234567.89 -> "1.2M", 12345 -> "12.3K". Exact value belongs in
 * title/tooltip; tables never compact (design §5).
 */
export function formatCompact(value: DecimalString): string {
  const negative = value.startsWith('-')
  const unsigned = negative ? value.slice(1) : value
  const [intPart = '0'] = unsigned.split('.')
  const digits = intPart.replace(/^0+(?=\d)/, '')
  const units: Array<[number, string]> = [
    [10, 'B'],
    [7, 'M'],
    [4, 'K'],
  ]
  for (const [minDigits, suffix] of units) {
    if (digits.length >= minDigits) {
      const wholeDigits = digits.length - (minDigits - 1)
      const whole = digits.slice(0, wholeDigits)
      const tenth = digits[wholeDigits] ?? '0'
      const trimmed = tenth === '0' ? whole : `${whole}.${tenth}`
      return `${negative ? '-' : ''}${trimmed}${suffix}`
    }
  }
  return formatDecimal(value)
}

export type ChangeDirection = 'up' | 'down' | 'flat' | 'none'
export type ChangeTone = 'positive' | 'negative' | 'neutral'

export interface ChangeDisplay {
  direction: ChangeDirection
  tone: ChangeTone
  label: string
}

/**
 * Previous-period change semantics (decision 4): arrow always shows
 * direction; colour only where good/bad is unambiguous — ROAS and
 * conversions up is positive, CPA up is negative, spend is neutral
 * (spending more is neither good nor bad without context). Colour is
 * never the only signal: arrow + signed percent always render.
 * changePct arrives as a JSON number (a percent, not money).
 */
export function changeDisplay(
  changePct: number | null | undefined,
  kind: 'spend' | 'conversions' | 'roas' | 'cpa' | 'neutral',
): ChangeDisplay {
  if (changePct === null || changePct === undefined) {
    return { direction: 'none', tone: 'neutral', label: NULL_DISPLAY }
  }
  const direction: ChangeDirection = changePct > 0 ? 'up' : changePct < 0 ? 'down' : 'flat'
  const arrow = direction === 'up' ? '▲' : direction === 'down' ? '▼' : '■'
  const sign = changePct > 0 ? '+' : ''
  const label = `${arrow} ${sign}${changePct.toFixed(2)}%`
  let tone: ChangeTone = 'neutral'
  if (direction !== 'flat') {
    if (kind === 'roas' || kind === 'conversions') {
      tone = direction === 'up' ? 'positive' : 'negative'
    } else if (kind === 'cpa') {
      tone = direction === 'up' ? 'negative' : 'positive'
    }
  }
  return { direction, tone, label }
}

/** Relative time for lastSyncUtc; timestamps are ISO UTC strings. */
export function formatRelativeTime(isoUtc: string | null | undefined, now = new Date()): string {
  if (!isoUtc) return 'never'
  const then = new Date(isoUtc).getTime()
  if (Number.isNaN(then)) return isoUtc
  const diffMs = now.getTime() - then
  const minutes = Math.floor(diffMs / 60_000)
  if (minutes < 1) return 'just now'
  if (minutes < 60) return `${minutes}m ago`
  const hours = Math.floor(minutes / 60)
  if (hours < 48) return `${hours}h ago`
  const days = Math.floor(hours / 24)
  return `${days}d ago`
}

export function channelLabel(channel: string): string {
  switch (channel.toLowerCase()) {
    case 'google':
      return 'Google'
    case 'meta':
      return 'Meta'
    case 'amazon':
      return 'Amazon'
    default:
      return channel
  }
}

/** Stable per-channel colours across pages (design §6). */
export const CHANNEL_COLORS: Record<string, string> = {
  google: '#4285f4',
  meta: '#1877f2',
  amazon: '#ff9900',
}

export function channelColor(channel: string): string {
  return CHANNEL_COLORS[channel.toLowerCase()] ?? '#8b5cf6'
}

/** Increment a digit string by one, string math only ("999" -> "1000"). */
function incrementDigits(digits: string): string {
  const chars = digits.split('')
  for (let i = chars.length - 1; i >= 0; i--) {
    if (chars[i] === '9') {
      chars[i] = '0'
    } else {
      chars[i] = String.fromCharCode(chars[i]!.charCodeAt(0) + 1)
      return chars.join('')
    }
  }
  return `1${chars.join('')}`
}

/**
 * CTR fraction as percent (T11 design §5): the API stores CTR as a
 * fraction decimal string ("0.0240"); render "2.40%" by decimal-string
 * point shift (x100) with half-up rounding to 2dp — never via float.
 * Exact for the API's 4dp fractions; extra digits round by string math.
 */
export function formatRatioPercent(value: DecimalString | null | undefined): string {
  if (value === null || value === undefined) return NULL_DISPLAY
  const negative = value.startsWith('-')
  const unsigned = negative ? value.slice(1) : value
  const [intRaw = '0', fracRaw = ''] = unsigned.split('.')
  const intPart = intRaw.replace(/^0+(?=\d)/, '')
  // Shift the point two places right: integer part grows by the first
  // two fraction digits (padded), the rest stays fractional.
  const shiftedInt = `${intPart}${(fracRaw + '00').slice(0, 2)}`.replace(/^0+(?=\d)/, '')
  const shiftedFrac = fracRaw.slice(2)
  let whole = shiftedInt
  let fraction = (shiftedFrac + '00').slice(0, 2)
  // Half-up on the first dropped digit, with carry into the whole part.
  if (shiftedFrac.length > 2 && shiftedFrac[2]! >= '5') {
    const bumped = incrementDigits(`${whole}${fraction}`)
    whole = bumped.slice(0, -2) || '0'
    fraction = bumped.slice(-2)
  }
  const isZero = /^0+$/.test(whole) && fraction === '00'
  return `${negative && !isZero ? '-' : ''}${groupInteger(whole)}.${fraction}%`
}
