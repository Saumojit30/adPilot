import type { DecimalString } from '../api/types'

/**
 * The single sanctioned DecimalString -> number conversion (T9 design
 * §4). Charts need JS numbers for geometry (point positions, axis
 * scale) only; every displayed figure is formatted from the original
 * string. ESLint bans Number(...) on decimal strings everywhere else
 * in src (probe-proven); parseFloat is banned globally (T8).
 */
export function decimalToChartNumber(value: DecimalString): number {
  return Number(value)
}
