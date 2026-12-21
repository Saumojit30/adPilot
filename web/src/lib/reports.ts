import type { ReportStatus } from '../api/types'

// Reports list/detail helpers (T14 design §6): URL status filter
// state with invalid-value correction (T11 pattern), prompt
// excerpt, terminal-state check for polling, plain-language
// violation text. No numeric parsing anywhere — figures in report
// content are verbatim text.

export const REPORT_STATUSES: ReportStatus[] = [
  'Queued',
  'Running',
  'Completed',
  'Failed',
]

export type ReportStatusFilter = ReportStatus | 'All'

export interface ReportListQuery {
  status: ReportStatusFilter
  page: number
  corrected: boolean
}

export function reportQueryFromQuery(
  query: Record<string, unknown>,
): ReportListQuery {
  let corrected = false
  let status: ReportStatusFilter = 'All'
  if (typeof query.status === 'string' && query.status !== '') {
    if ((REPORT_STATUSES as string[]).includes(query.status)) {
      status = query.status as ReportStatus
    } else {
      corrected = true
    }
  }

  let page = 1
  if (typeof query.page === 'string' && query.page !== '') {
    const parsed = Number.parseInt(query.page, 10)
    if (Number.isInteger(parsed) && parsed >= 1 && String(parsed) === query.page) {
      page = parsed
    } else {
      corrected = true
    }
  }

  return { status, page, corrected }
}

export function isTerminalStatus(status: string): boolean {
  return status === 'Completed' || status === 'Failed'
}

export function promptExcerpt(prompt: string, maxLength = 80): string {
  const flat = prompt.replace(/\s+/g, ' ').trim()
  return flat.length <= maxLength ? flat : `${flat.slice(0, maxLength - 1)}…`
}

/** Plain-language line for one validator violation object. */
export function violationText(violation: unknown): string {
  if (typeof violation === 'string') return violation
  if (violation !== null && typeof violation === 'object') {
    const record = violation as Record<string, unknown>
    const figure = record.figure ?? record.value ?? record.text
    const reason = record.reason ?? record.message ?? record.detail
    const parts = [figure, reason]
      .filter((p): p is string => typeof p === 'string' && p !== '')
    if (parts.length > 0) return parts.join(' — ')
    return JSON.stringify(violation)
  }
  return String(violation)
}
