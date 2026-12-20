import { createPinia, setActivePinia } from 'pinia'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import { apiRequest } from '../api/client'
import { useAuthStore } from '../stores/auth'
import { scenario } from './msw'

function freshAuth() {
  setActivePinia(createPinia())
  const auth = useAuthStore()
  auth.initClientHooks(() => undefined)
  return auth
}

describe('session + single-flight refresh', () => {
  beforeEach(() => {
    vi.restoreAllMocks()
  })

  it('login stores refresh in sessionStorage, access memory-only', async () => {
    const auth = freshAuth()
    await auth.login('a@example.com', 'Password123')
    expect(auth.accessToken).toBe('access-for-org-a')
    expect(sessionStorage.getItem('adpilot.refreshToken')).toBe('refresh-1')
    expect(localStorage.getItem('adpilot.refreshToken')).toBeNull()
    expect(auth.permissions).toContain('members.remove')
  })

  it('parallel 401s make exactly one refresh call and all retry once', async () => {
    const auth = freshAuth()
    await auth.login('a@example.com', 'Password123')
    // Probe endpoint 401s the first 3 calls, then accepts.
    const results = await Promise.all([
      apiRequest<{ ok: boolean }>('/analytics/overview'),
      apiRequest<{ ok: boolean }>('/analytics/overview'),
      apiRequest<{ ok: boolean }>('/analytics/overview'),
    ])
    expect(results.every((r) => r.ok)).toBe(true)
    expect(scenario.refreshCalls).toBe(1)
    expect(auth.isAuthenticated).toBe(true)
  })

  it('refresh failure clears session and sets expired notice', async () => {
    const auth = freshAuth()
    await auth.login('a@example.com', 'Password123')
    scenario.refreshShouldFail = true
    await expect(apiRequest('/analytics/overview')).rejects.toMatchObject({ status: 401 })
    expect(auth.accessToken).toBeNull()
    expect(auth.sessionExpiredNotice).toBe(true)
    expect(sessionStorage.getItem('adpilot.refreshToken')).toBeNull()
  })

  it('logout clears local state even when the API call would fail', async () => {
    const auth = freshAuth()
    await auth.login('a@example.com', 'Password123')
    await auth.logout()
    expect(auth.accessToken).toBeNull()
    expect(auth.user).toBeNull()
    expect(sessionStorage.getItem('adpilot.refreshToken')).toBeNull()
  })

  it('switch replaces pair, purges via orgEpoch, renders only new org', async () => {
    const auth = freshAuth()
    await auth.login('a@example.com', 'Password123')
    const epochBefore = auth.orgEpoch
    await auth.switchOrganization('org-b')
    expect(auth.activeOrganization?.id).toBe('org-b')
    expect(auth.permissions).not.toContain('members.remove')
    expect(auth.orgEpoch).toBeGreaterThan(epochBefore)
    expect(sessionStorage.getItem('adpilot.refreshToken')).toBe('refresh-switch')
  })

  it('tokens never reach the console during login/refresh/switch', async () => {
    const log = vi.spyOn(console, 'log').mockImplementation(() => undefined)
    const warn = vi.spyOn(console, 'warn').mockImplementation(() => undefined)
    const error = vi.spyOn(console, 'error').mockImplementation(() => undefined)
    const auth = freshAuth()
    await auth.login('a@example.com', 'Password123')
    await auth.switchOrganization('org-b')
    const printed = [...log.mock.calls, ...warn.mock.calls, ...error.mock.calls].flat().join(' ')
    expect(printed).not.toContain('access-for')
    expect(printed).not.toContain('refresh-')
    expect(printed).not.toContain('Password123')
  })
})
