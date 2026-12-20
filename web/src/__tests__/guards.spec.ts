import { describe, expect, it } from 'vitest'
import { guardDecision, sessionState } from '../router/guards'

describe('guard matrix', () => {
  it('maps session states', () => {
    expect(sessionState(false, false)).toBe('anonymous')
    expect(sessionState(true, false)).toBe('no-org')
    expect(sessionState(true, true)).toBe('with-org')
  })

  it('guest-only routes bounce authenticated users', () => {
    expect(guardDecision('guest-only', 'anonymous')).toEqual({ action: 'allow' })
    expect(guardDecision('guest-only', 'with-org')).toEqual({ action: 'redirect', to: '/' })
    expect(guardDecision('guest-only', 'no-org')).toEqual({
      action: 'redirect',
      to: '/create-organization',
    })
  })

  it('auth-org routes funnel no-org users to create-organization', () => {
    expect(guardDecision('auth-org', 'anonymous')).toEqual({
      action: 'redirect',
      to: '/login',
    })
    expect(guardDecision('auth-org', 'no-org')).toEqual({
      action: 'redirect',
      to: '/create-organization',
    })
    expect(guardDecision('auth-org', 'with-org')).toEqual({ action: 'allow' })
  })

  it('auth routes allow no-org, public allows everyone', () => {
    expect(guardDecision('auth', 'no-org')).toEqual({ action: 'allow' })
    expect(guardDecision('public', 'anonymous')).toEqual({ action: 'allow' })
  })
})
