// Date-range state (T9 design §3, decisions 2/3): presets end
// yesterday UTC (today is a partial sync day), default 30 days, the
// UI always sends explicit from/to, and state lives in the URL query
// so links are shareable and refresh/back preserve the view.

export interface DateRange {
  from: string
  to: string
}

export const RANGE_PRESETS = [7, 30, 60] as const
export const DEFAULT_PRESET_DAYS = 30
export const MAX_RANGE_DAYS = 366

function toIsoDate(date: Date): string {
  return date.toISOString().slice(0, 10)
}

/** Yesterday in UTC as yyyy-MM-dd (preset end, matching T7 default). */
export function yesterdayUtc(now = new Date()): string {
  const d = new Date(Date.UTC(now.getUTCFullYear(), now.getUTCMonth(), now.getUTCDate()))
  d.setUTCDate(d.getUTCDate() - 1)
  return toIsoDate(d)
}

export function presetRange(days: number, now = new Date()): DateRange {
  const to = yesterdayUtc(now)
  const end = new Date(`${to}T00:00:00Z`)
  end.setUTCDate(end.getUTCDate() - (days - 1))
  return { from: toIsoDate(end), to }
}

export function defaultRange(now = new Date()): DateRange {
  return presetRange(DEFAULT_PRESET_DAYS, now)
}

const ISO_DATE = /^\d{4}-\d{2}-\d{2}$/

export function isValidRange(range: DateRange): boolean {
  if (!ISO_DATE.test(range.from) || !ISO_DATE.test(range.to)) return false
  const from = new Date(`${range.from}T00:00:00Z`)
  const to = new Date(`${range.to}T00:00:00Z`)
  if (Number.isNaN(from.getTime()) || Number.isNaN(to.getTime())) return false
  // Reject overflow dates like 2026-02-31 that Date would roll over.
  if (toIsoDate(from) !== range.from || toIsoDate(to) !== range.to) return false
  const days = (to.getTime() - from.getTime()) / 86_400_000 + 1
  return days >= 1 && days <= MAX_RANGE_DAYS
}

/**
 * Read from/to from URL query; invalid or partial values fall back to
 * the default preset (the caller corrects the URL, design §3).
 */
export function rangeFromQuery(
  query: Record<string, unknown>,
  now = new Date(),
): { range: DateRange; corrected: boolean } {
  const from = typeof query.from === 'string' ? query.from : undefined
  const to = typeof query.to === 'string' ? query.to : undefined
  if (from === undefined && to === undefined) {
    return { range: defaultRange(now), corrected: false }
  }
  if (from !== undefined && to !== undefined && isValidRange({ from, to })) {
    return { range: { from, to }, corrected: false }
  }
  return { range: defaultRange(now), corrected: true }
}

/** Which preset (if any) the range exactly matches, for chip state. */
export function matchingPreset(range: DateRange, now = new Date()): number | null {
  for (const days of RANGE_PRESETS) {
    const preset = presetRange(days, now)
    if (preset.from === range.from && preset.to === range.to) return days
  }
  return null
}
