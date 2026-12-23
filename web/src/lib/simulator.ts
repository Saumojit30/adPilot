import type { DecimalString } from '../api/types'

// Budget simulator client logic (T16 design §8). Slider state is
// integer cents derived by STRING parsing of the API decimal
// strings — no float money math anywhere. parseInt on digit strings
// yields exact integers; formatting is string assembly. The server
// recomputes every projection and saved snapshot; client figures
// are display only.

export const SIM_WINDOWS = [30, 60, 90] as const
export type SimWindow = (typeof SIM_WINDOWS)[number]

export interface SimWindowQuery {
  days: SimWindow
  corrected: boolean
}

export function simWindowFromQuery(
  query: Record<string, unknown>,
): SimWindowQuery {
  // `windowDays` is the alert-link spelling; `days` is the
  // simulator's own URL state. Accept both, windowDays first.
  const raw =
    typeof query.windowDays === 'string' && query.windowDays !== ''
      ? query.windowDays
      : query.days
  if (typeof raw !== 'string' || raw === '') {
    return { days: 30, corrected: false }
  }
  const parsed = Number.parseInt(raw, 10)
  if (
    (SIM_WINDOWS as readonly number[]).includes(parsed) &&
    String(parsed) === raw
  ) {
    return { days: parsed as SimWindow, corrected: false }
  }
  return { days: 30, corrected: true }
}

export interface SimulationAllocationInput {
  channel: string
  dailySpend: DecimalString
}

/**
 * POST /simulations/project body. The API contract field is
 * `windowDays` (strict unknown-field validation rejects `days`;
 * only the baseline GET query parameter is `days`). CI
 * 51224370437 caught the UI sending `days` here.
 */
export interface SimulationProjectRequest {
  windowDays: SimWindow
  mode: 'custom' | 'optimize'
  totalDailyBudget: DecimalString
  allocations?: SimulationAllocationInput[]
}

export function simulationProjectRequest(
  windowDays: SimWindow,
  mode: 'custom' | 'optimize',
  totalDailyBudget: DecimalString,
  allocations?: SimulationAllocationInput[],
): SimulationProjectRequest {
  return {
    windowDays,
    mode,
    totalDailyBudget,
    ...(allocations ? { allocations } : {}),
  }
}

/** POST /simulations/scenarios body (same windowDays contract). */
export interface SimulationSaveScenarioRequest {
  name: string
  windowDays: SimWindow
  mode: 'custom'
  totalDailyBudget: DecimalString
  allocations: SimulationAllocationInput[]
}

export function simulationSaveScenarioRequest(
  name: string,
  windowDays: SimWindow,
  totalDailyBudget: DecimalString,
  allocations: SimulationAllocationInput[],
): SimulationSaveScenarioRequest {
  return { name, windowDays, mode: 'custom', totalDailyBudget, allocations }
}

/** Decimal string -> integer cents, string math only (half-up >2dp). */
export function centsFromDecimalString(value: DecimalString): number {
  const negative = value.startsWith('-')
  const unsigned = negative ? value.slice(1) : value
  const [intPart = '0', fracRaw = ''] = unsigned.split('.')
  const frac = (fracRaw + '00').slice(0, 2)
  let cents =
    Number.parseInt(intPart.replace(/^0+(?=\d)/, ''), 10) * 100 +
    Number.parseInt(frac, 10)
  if (fracRaw.length > 2 && fracRaw[2]! >= '5') cents += 1
  return negative ? -cents : cents
}

/** Integer cents -> decimal string "1234.56" (exact). */
export function decimalStringFromCents(cents: number): DecimalString {
  const negative = cents < 0
  const abs = Math.abs(Math.trunc(cents))
  const whole = Math.floor(abs / 100)
  const frac = String(abs % 100).padStart(2, '0')
  return `${negative ? '-' : ''}${whole}.${frac}` as DecimalString
}

/**
 * Total-lock redistribution (design §8): set one channel to
 * `targetCents`; the delta is taken from / given to the other
 * channels proportionally to their current allocation, clamped to
 * [0, hardMax], integer cents, residual to the largest other
 * channel. The total is preserved exactly when feasible; when the
 * others cannot absorb the delta the moved channel is clamped so
 * the total still holds.
 */
export function redistributeTotalLock(
  allocations: Record<string, number>,
  hardMaxCents: Record<string, number>,
  channel: string,
  targetCents: number,
): Record<string, number> {
  const channels = Object.keys(allocations)
  const total = channels.reduce((sum, c) => sum + (allocations[c] ?? 0), 0)
  const others = channels.filter((c) => c !== channel)
  const clampedTarget = Math.max(
    0,
    Math.min(targetCents, hardMaxCents[channel] ?? targetCents),
  )
  if (others.length === 0) {
    return { ...allocations, [channel]: clampedTarget }
  }

  const othersTotal = total - clampedTarget
  const othersCapacity = others.reduce(
    (sum, c) => sum + (hardMaxCents[c] ?? 0),
    0,
  )
  // Others must hold othersTotal within [0, capacity]; clamp target
  // so the invariant total is always satisfiable.
  let finalTarget = clampedTarget
  let finalOthersTotal = othersTotal
  if (finalOthersTotal < 0) {
    finalTarget = total
    finalOthersTotal = 0
  } else if (finalOthersTotal > othersCapacity) {
    finalTarget = total - othersCapacity
    finalOthersTotal = othersCapacity
  }

  const previousOthersTotal = others.reduce(
    (sum, c) => sum + (allocations[c] ?? 0),
    0,
  )
  const next: Record<string, number> = { [channel]: finalTarget }
  let assigned = 0
  const ordered = [...others].sort(
    (a, b) => (allocations[b] ?? 0) - (allocations[a] ?? 0),
  )
  ordered.forEach((other, index) => {
    const cap = hardMaxCents[other] ?? 0
    let value: number
    if (index === ordered.length - 1) {
      value = finalOthersTotal - assigned
    } else if (previousOthersTotal > 0) {
      value = Math.round(
        (finalOthersTotal * (allocations[other] ?? 0)) / previousOthersTotal,
      )
    } else {
      value = Math.floor(finalOthersTotal / others.length)
    }
    value = Math.max(0, Math.min(value, cap))
    // If clamping starved the remainder, the last channel absorbs
    // it (bounded by its own cap check above via final total).
    next[other] = value
    assigned += value
  })

  // Residual fix-up if caps distorted the sum: push/pull cents on
  // the largest other channel within its bounds.
  let residual = total - channels.reduce((sum, c) => sum + (next[c] ?? 0), 0)
  if (residual !== 0) {
    for (const other of ordered) {
      const cap = hardMaxCents[other] ?? 0
      const current = next[other] ?? 0
      const adjusted = Math.max(0, Math.min(current + residual, cap))
      residual -= adjusted - current
      next[other] = adjusted
      if (residual === 0) break
    }
  }
  if (residual !== 0) {
    // Last resort: the moved channel absorbs it within hard max.
    const cap = hardMaxCents[channel] ?? finalTarget
    next[channel] = Math.max(
      0,
      Math.min((next[channel] ?? 0) + residual, cap),
    )
  }
  return next
}

const WARNING_COPY: Record<string, string> = {
  no_data: 'No spend history in this window — no curve can be fitted.',
  sparse_data:
    'Too little varied history to fit a saturation curve; a linear estimate is used.',
  low_confidence:
    'Low confidence: treat this projection as directional only. The optimizer will not increase this channel.',
  saturation_not_observed:
    'History shows no diminishing returns yet, so returns are capped at linear — real gains may be smaller.',
  implausible_curve:
    'The fitted curve was implausible and was replaced with a linear estimate.',
  partial_coverage: 'Some days in the window have no synced data.',
  stale_data: 'Data may be stale — the last sync is over 36 hours old.',
  extrapolation_beyond_historical_max:
    'Above the highest daily spend seen in this window; the curve is extrapolating.',
  extrapolation_beyond_2x_historical_max:
    'More than twice the highest daily spend seen; extrapolation is highly uncertain.',
  at_recommended_min: 'At the recommended minimum (50% of current).',
  at_recommended_max: 'At the recommended maximum (150% of current).',
  total_budget_changed: 'Total daily budget differs from the current total.',
}

export function warningCopy(code: string): string {
  return WARNING_COPY[code] ?? code
}

const REASON_COPY: Record<string, string> = {
  highest_marginal_return: 'Highest marginal return',
  at_recommended_max: 'At recommended maximum',
  at_recommended_min: 'At recommended minimum',
  low_confidence_not_increased: 'Low confidence — not increased',
  no_data: 'No data',
}

export function reasonCopy(code: string): string {
  return REASON_COPY[code] ?? code
}

/**
 * Route from an anomaly alert into the simulator, pre-selecting
 * the alert's channel context (wrap-up demo flow). windowDays is
 * the spelling simWindowFromQuery accepts as an alias.
 */
export function simulatorRouteForChannel(
  channel: string,
  windowDays: SimWindow = 30,
): { path: string; query: Record<string, string> } {
  return {
    path: '/simulator',
    query: { windowDays: String(windowDays), channel },
  }
}

/**
 * Parse ?channel= for simulator focus. Returns the lowercased
 * channel slug, or null when absent/malformed; the view only
 * highlights when the channel exists in the baseline, so an
 * unknown channel is ignored, never an error.
 */
export function simChannelFromQuery(
  query: Record<string, unknown>,
): string | null {
  const raw = query.channel
  if (typeof raw !== 'string') return null
  const slug = raw.trim().toLowerCase()
  return /^[a-z0-9_-]+$/.test(slug) ? slug : null
}
