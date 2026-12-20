import type { DecimalString } from '../api/types'

/**
 * Format a decimal-string amount for display without ever converting
 * it to a float: grouping is string manipulation on the integer part,
 * fraction digits are padded/truncated as text (display only).
 */
export function formatMoney(value: DecimalString, currency: string): string {
  const negative = value.startsWith('-')
  const unsigned = negative ? value.slice(1) : value
  const [intPart = '0', fracPart = ''] = unsigned.split('.')
  const grouped = intPart.replace(/\B(?=(\d{3})+(?!\d))/g, ',')
  const fraction = (fracPart + '00').slice(0, 2)
  return `${negative ? '-' : ''}${currency} ${grouped}.${fraction}`
}
