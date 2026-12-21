import { describe, expect, it } from 'vitest'
import type { DecimalString } from '../api/types'
import { formatMoney } from '../lib/money'
import { visibleNavItems } from '../lib/nav'

describe('formatMoney (string-only, no float)', () => {
  it('groups thousands and pads fraction', () => {
    expect(formatMoney('1234567.5' as DecimalString, 'INR')).toBe('INR 1,234,567.50')
    expect(formatMoney('0' as DecimalString, 'USD')).toBe('USD 0.00')
    expect(formatMoney('-42.999' as DecimalString, 'EUR')).toBe('-EUR 42.99')
  })
})

describe('permission nav (hiding is UX, API enforces)', () => {
  it('viewer sees analytics but no members/audit affordances', () => {
    const labels = visibleNavItems([
      'adaccounts.read',
      'organizations.current.read',
      'analytics.read',
      'anomalies.read',
    ]).map((i) => i.label)
    expect(labels).toContain('Dashboard')
    expect(labels).toContain('Alerts')
    expect(labels).not.toContain('Members')
    expect(labels).not.toContain('Audit log')
  })

  it('alerts nav gates on anomalies.read, not analytics.read (T11)', () => {
    const analyticsOnly = visibleNavItems(['analytics.read']).map((i) => i.label)
    expect(analyticsOnly).not.toContain('Alerts')
    const anomaliesOnly = visibleNavItems(['anomalies.read']).map((i) => i.label)
    expect(anomaliesOnly).toContain('Alerts')
    expect(anomaliesOnly).not.toContain('Dashboard')
  })

  it('owner sees members and audit', () => {
    const labels = visibleNavItems([
      'analytics.read',
      'anomalies.read',
      'adaccounts.read',
      'invitations.manage',
      'audit.read',
    ]).map((i) => i.label)
    expect(labels).toContain('Members')
    expect(labels).toContain('Audit log')
  })
})
