import { flushPromises, mount } from '@vue/test-utils'
import { http, HttpResponse } from 'msw'
import { createPinia } from 'pinia'
import { describe, expect, it, vi } from 'vitest'
import { createMemoryHistory, createRouter } from 'vue-router'
import { renderReportMarkdown } from '../lib/markdown'
import {
  copyReportMarkdown,
  promptExcerpt,
  reportMarkdownForExport,
  reportQueryFromQuery,
  violationText,
} from '../lib/reports'
import { useAuthStore } from '../stores/auth'
import ReportDetailView from '../views/ReportDetailView.vue'
import ReportsView from '../views/ReportsView.vue'
import { server } from './msw'

// T14 reports UI (FR-6.3–6.5, design §6/§7): sanitized markdown
// (XSS payloads inert), citation linkify, generate gating, detail
// polling stop conditions, failed state, tool-call log gating.

const completedDetail = {
  id: 'report-1',
  status: 'Completed',
  prompt: 'Summarize last week',
  from: '2026-12-01',
  to: '2026-12-07',
  requestedBy: 'user-1',
  requestedByName: 'A User',
  createdUtc: '2026-12-21T12:00:00',
  completedUtc: '2026-12-21T12:01:00',
  contentMarkdown: '## Summary\nSpend was 1234.5000 INR [tc:1].',
  citations: [{ toolCallId: '1', toolName: 'get_performance_summary' }],
  modelName: 'fake-llm',
  promptVersion: 'report-v1',
  failureReason: null,
  violations: [],
}

function detailHandler(body: unknown) {
  return http.get('/api/v1/reports/report-1', () => HttpResponse.json(body as object))
}
const toolCallsHandler = http.get('/api/v1/reports/report-1/tool-calls', () =>
  HttpResponse.json([
    {
      toolCallId: '1',
      toolName: 'get_performance_summary',
      arguments: { from: '2026-12-01', to: '2026-12-07' },
      rowCount: 1,
      latencyMs: 42,
      outcome: 'success',
    },
  ]),
)

async function mountView(
  component: typeof ReportsView | typeof ReportDetailView,
  path: string,
  permissions: string[],
) {
  const pinia = createPinia()
  const router = createRouter({
    history: createMemoryHistory(),
    routes: [
      { path: '/reports', component: ReportsView },
      { path: '/reports/:id', component: ReportDetailView },
    ],
  })
  await router.push(path)
  await router.isReady()
  const wrapper = mount(component, { global: { plugins: [pinia, router] } })
  const auth = useAuthStore(pinia)
  auth.initClientHooks(() => undefined)
  auth.accessToken = 'access-for-org-a'
  auth.permissions = permissions
  auth.activeOrganization = { id: 'org-a', name: 'Org A', role: 'Owner' }
  await flushPromises()
  return { wrapper, router, auth }
}

describe('markdown rendering safety (design §7)', () => {
  it('script and event-handler markup renders inert', () => {
    const html = renderReportMarkdown(
      '## Hi <script>alert(1)</script>\n\n' +
        '<img src=x onerror="alert(2)">\n\n' +
        '[click](javascript:alert(3))\n\n' +
        'Campaign <b onclick="alert(4)">Brand</b> spent 100 [tc:1].',
    )
    expect(html).not.toContain('<script')
    expect(html).not.toContain('onerror')
    expect(html).not.toContain('onclick')
    expect(html).not.toContain('javascript:')
    expect(html).not.toContain('<img')
    expect(html).toContain('Brand')
    expect(html).toContain('href="#citation-1"')
  })

  it('figures render verbatim, tables and code survive, citations linkify outside code', () => {
    const html = renderReportMarkdown(
      '| Channel | Spend |\n|---|---|\n| Google | 1234.5000 [tc:1] |\n\n' +
        '`[tc:9]` in code stays literal, [tc:2] links.',
    )
    expect(html).toContain('1234.5000')
    expect(html).toContain('<table>')
    expect(html).toContain('href="#citation-1"')
    expect(html).toContain('href="#citation-2"')
    expect(html).not.toContain('href="#citation-9"')
    expect(html).toContain('[tc:9]')
  })

  it('external links get noopener', () => {
    const html = renderReportMarkdown('[docs](https://example.com/x)')
    expect(html).toContain('rel="noopener noreferrer"')
  })
})

describe('reports helpers', () => {
  it('URL status filter parsing with invalid fallback', () => {
    expect(reportQueryFromQuery({})).toEqual({
      status: 'All',
      page: 1,
      corrected: false,
    })
    expect(reportQueryFromQuery({ status: 'Failed', page: '2' })).toEqual({
      status: 'Failed',
      page: 2,
      corrected: false,
    })
    expect(reportQueryFromQuery({ status: 'Bogus', page: '-1' })).toEqual({
      status: 'All',
      page: 1,
      corrected: true,
    })
  })

  it('prompt excerpt and violation text', () => {
    expect(promptExcerpt('  hello\n world ')).toBe('hello world')
    expect(promptExcerpt('x'.repeat(100))).toHaveLength(80)
    expect(violationText({ figure: '9999', reason: 'no citation' })).toBe(
      '9999 — no citation',
    )
    expect(violationText('plain')).toBe('plain')
  })
})

describe('reports list + generate (FR-6.3)', () => {
  it('viewer sees history but no generate form', async () => {
    server.use(
      http.get('/api/v1/reports', () =>
        HttpResponse.json({
          items: [
            {
              id: 'report-1',
              status: 'Completed',
              prompt: 'Summarize last week',
              from: '2026-12-01',
              to: '2026-12-07',
              requestedBy: 'user-1',
              requestedByName: 'A User',
              createdUtc: '2026-12-21T12:00:00',
              completedUtc: '2026-12-21T12:01:00',
            },
          ],
          page: 1,
          pageSize: 20,
          total: 1,
        }),
      ),
    )
    const { wrapper } = await mountView(ReportsView, '/reports', ['reports.read'])
    expect(wrapper.text()).toContain('Summarize last week')
    expect(wrapper.text()).toContain('Completed')
    expect(wrapper.find('#report-prompt').exists()).toBe(false)
  })

  it('analyst generates and lands on the detail page', async () => {
    let posted: unknown = null
    server.use(
      http.get('/api/v1/reports', () =>
        HttpResponse.json({ items: [], page: 1, pageSize: 20, total: 0 }),
      ),
      http.post('/api/v1/reports', async ({ request }) => {
        posted = await request.json()
        return HttpResponse.json(
          { id: 'report-1', status: 'Queued' },
          { status: 202 },
        )
      }),
      detailHandler({ ...completedDetail, status: 'Queued', contentMarkdown: null }),
      toolCallsHandler,
    )
    const { wrapper, router } = await mountView(ReportsView, '/reports', [
      'reports.read',
      'reports.generate',
    ])
    await wrapper.find('#report-prompt').setValue('Summarize last week')
    await wrapper.find('form').trigger('submit')
    await flushPromises()
    expect(posted).toMatchObject({ prompt: 'Summarize last week' })
    expect(router.currentRoute.value.path).toBe('/reports/report-1')
  })
})

describe('report detail (FR-6.3–6.5)', () => {
  it('completed renders content, citations, tool-call log, export', async () => {
    server.use(detailHandler(completedDetail), toolCallsHandler)
    const { wrapper } = await mountView(ReportDetailView, '/reports/report-1', [
      'reports.read',
      'reports.generate',
    ])
    expect(wrapper.text()).toContain('Spend was 1234.5000 INR')
    expect(wrapper.text()).toContain('[tc:1] get_performance_summary')
    expect(wrapper.text()).toContain('Tool-call log')
    expect(wrapper.text()).toContain('Export .md')
    expect(wrapper.find('a[href="#citation-1"]').exists()).toBe(true)
  })

  it('viewer detail hides the tool-call log', async () => {
    server.use(detailHandler(completedDetail), toolCallsHandler)
    const { wrapper } = await mountView(ReportDetailView, '/reports/report-1', [
      'reports.read',
    ])
    expect(wrapper.text()).toContain('Spend was 1234.5000 INR')
    expect(wrapper.text()).not.toContain('Tool-call log')
  })

  it('failed shows reason and violations, no content', async () => {
    server.use(
      detailHandler({
        ...completedDetail,
        status: 'Failed',
        contentMarkdown: null,
        citations: [],
        failureReason: 'numeric validation failed after one repair',
        violations: [{ figure: '9999', reason: 'no citation' }],
      }),
      toolCallsHandler,
    )
    const { wrapper } = await mountView(ReportDetailView, '/reports/report-1', [
      'reports.read',
      'reports.generate',
    ])
    expect(wrapper.text()).toContain('Generation failed')
    expect(wrapper.text()).toContain('9999 — no citation')
    expect(wrapper.text()).not.toContain('Spend was')
    expect(wrapper.text()).toContain('Generate again')
  })

  it('polls while Queued and stops at Completed', async () => {
    vi.useFakeTimers()
    try {
      let calls = 0
      server.use(
        http.get('/api/v1/reports/report-1', () => {
          calls++
          return HttpResponse.json(
            calls < 3
              ? { ...completedDetail, status: 'Running', contentMarkdown: null }
              : completedDetail,
          )
        }),
        toolCallsHandler,
      )
      const { wrapper } = await mountView(ReportDetailView, '/reports/report-1', [
        'reports.read',
        'reports.generate',
      ])
      expect(wrapper.text()).toContain('Generating…')
      await vi.advanceTimersByTimeAsync(3000)
      await flushPromises()
      await vi.advanceTimersByTimeAsync(3000)
      await flushPromises()
      expect(wrapper.text()).toContain('Spend was 1234.5000 INR')
      const settled = calls
      await vi.advanceTimersByTimeAsync(9000)
      await flushPromises()
      expect(calls).toBe(settled)
    } finally {
      vi.useRealTimers()
    }
  })
})

describe('copy markdown (wrap-up)', () => {
  const citations = [{ toolCallId: '1', toolName: 'get_performance_summary' }]

  it('builds export-identical markdown with citations footer', () => {
    expect(
      reportMarkdownForExport('## Summary\nSpend 1 [tc:1].', citations),
    ).toBe(
      '## Summary\nSpend 1 [tc:1].\n\n## Citations\n' +
        '- [tc:1] get_performance_summary\n',
    )
    expect(reportMarkdownForExport('plain', [])).toBe('plain')
  })

  it('copies via clipboard and reports denial without throwing', async () => {
    const writeText = vi.fn().mockResolvedValue(undefined)
    await expect(
      copyReportMarkdown('body', citations, { writeText }),
    ).resolves.toBe(true)
    expect(writeText).toHaveBeenCalledWith(
      'body\n\n## Citations\n- [tc:1] get_performance_summary\n',
    )
    await expect(
      copyReportMarkdown('body', [], {
        writeText: vi.fn().mockRejectedValue(new Error('denied')),
      }),
    ).resolves.toBe(false)
    await expect(copyReportMarkdown('body', [], undefined)).resolves.toBe(
      false,
    )
  })
})
