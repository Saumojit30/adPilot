import type { ReportCitationDto, ReportStatus } from '../api/types'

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

/**
 * Markdown exactly as the .md export serves it: stored content
 * verbatim plus the citations footer (ReportsController.Export).
 * Copy uses this so clipboard and download never diverge.
 */
export function reportMarkdownForExport(
  contentMarkdown: string,
  citations: ReportCitationDto[],
): string {
  if (citations.length === 0) return contentMarkdown
  const footer = citations
    .map((c) => `- [tc:${c.toolCallId}] ${c.toolName}`)
    .join('\n')
  return `${contentMarkdown}\n\n## Citations\n${footer}\n`
}

export interface ClipboardLike {
  writeText(text: string): Promise<void>
}

/**
 * Copy via the Clipboard API. Returns false (never throws) when
 * unavailable or denied — insecure context, permissions — so the
 * view can show a fallback message pointing at Export .md.
 */
export async function copyReportMarkdown(
  contentMarkdown: string,
  citations: ReportCitationDto[],
  clipboard: ClipboardLike | undefined = globalThis.navigator?.clipboard,
): Promise<boolean> {
  if (!clipboard) return false
  try {
    await clipboard.writeText(
      reportMarkdownForExport(contentMarkdown, citations),
    )
    return true
  } catch {
    return false
  }
}
