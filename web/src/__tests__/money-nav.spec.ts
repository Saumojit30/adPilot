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
    ]).map((i) => i.label)
    expect(labels).toContain('Dashboard')
    expect(labels).not.toContain('Members')
    expect(labels).not.toContain('Audit log')
  })

  it('owner sees members and audit', () => {
    const labels = visibleNavItems([
      'analytics.read',
      'adaccounts.read',
      'invitations.manage',
      'audit.read',
    ]).map((i) => i.label)
    expect(labels).toContain('Members')
    expect(labels).toContain('Audit log')
  })
})
