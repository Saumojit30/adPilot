import { http, HttpResponse } from 'msw'
import { setupServer } from 'msw/node'

// Contract-shaped fixtures (api-contract examples). Mutable scenario
// state lets each test steer login/refresh/switch outcomes.
export const scenario = {
  refreshCalls: 0,
  refreshShouldFail: false,
  loginStatus: 200,
  protectedCalls: 0,
  switchShould403: false,
}

export function resetScenario() {
  scenario.refreshCalls = 0
  scenario.refreshShouldFail = false
  scenario.loginStatus = 200
  scenario.protectedCalls = 0
  scenario.switchShould403 = false
}

const orgA = { id: 'org-a', name: 'Org A', role: 'Owner' }
const orgB = { id: 'org-b', name: 'Org B', role: 'Viewer' }
const memberships = [
  { organizationId: 'org-a', name: 'Org A', role: 'Owner' },
  { organizationId: 'org-b', name: 'Org B', role: 'Viewer' },
]
const ownerPermissions = [
  'adaccounts.read',
  'adaccounts.write',
  'adaccounts.sync',
  'organizations.current.read',
  'members.read',
  'invitations.manage',
  'audit.read',
  'analytics.read',
  'members.role.change',
  'members.remove',
]
const viewerPermissions = ['adaccounts.read', 'organizations.current.read', 'analytics.read']

function authBody(active: typeof orgA | typeof orgB, refreshToken: string) {
  return {
    accessToken: `access-for-${active.id}`,
    refreshToken,
    expiresInSeconds: 900,
    user: { id: 'user-1', email: 'a@example.com', displayName: 'A User' },
    activeOrganization: active,
    memberships,
    permissions: active.id === 'org-a' ? ownerPermissions : viewerPermissions,
  }
}

function problem(status: number, code: string, title: string, extra: object = {}) {
  return HttpResponse.json(
    { type: 'about:blank', title, status, code, correlationId: 'corr-1', ...extra },
    { status, headers: { 'Content-Type': 'application/problem+json' } },
  )
}

export const handlers = [
  http.post('/api/v1/auth/login', async ({ request }) => {
    if (scenario.loginStatus === 429) {
      return problem(429, 'auth.rate_limited', 'Too many login attempts')
    }
    if (scenario.loginStatus === 401) {
      return problem(401, 'auth.invalid_credentials', 'Invalid credentials', {
        detail: 'Email or password is incorrect.',
      })
    }
    const body = (await request.json()) as { email: string }
    if (body.email === 'invalid@example.com') {
      return problem(400, 'validation.failed', 'Validation failed', {
        errors: { email: ['Email is invalid.'] },
      })
    }
    return HttpResponse.json(authBody(orgA, 'refresh-1'))
  }),
  http.post('/api/v1/auth/register', () =>
    HttpResponse.json(
      { user: { id: 'user-1', email: 'a@example.com', displayName: 'A User' } },
      { status: 201 },
    ),
  ),
  http.post('/api/v1/auth/refresh', () => {
    scenario.refreshCalls++
    if (scenario.refreshShouldFail) {
      return problem(401, 'auth.unauthorized', 'Session expired')
    }
    return HttpResponse.json(authBody(orgA, `refresh-${scenario.refreshCalls + 1}`))
  }),
  http.post('/api/v1/auth/logout', () => new HttpResponse(null, { status: 204 })),
  http.post('/api/v1/auth/switch-organization', async ({ request }) => {
    if (scenario.switchShould403) {
      return problem(403, 'tenant.forbidden', 'Forbidden', {
        detail: 'You are not a member of that organization.',
      })
    }
    const body = (await request.json()) as { organizationId: string }
    return HttpResponse.json(
      authBody(body.organizationId === 'org-b' ? orgB : orgA, 'refresh-switch'),
    )
  }),
  http.get('/api/v1/me', ({ request }) => {
    const auth = request.headers.get('authorization') ?? ''
    const active = auth.includes('org-b') ? orgB : orgA
    return HttpResponse.json({
      user: { id: 'user-1', email: 'a@example.com', displayName: 'A User' },
      activeOrganization: active,
      memberships,
      permissions: active.id === 'org-a' ? ownerPermissions : viewerPermissions,
    })
  }),
  // Protected probe: 401 until the refreshed token arrives.
  http.get('/api/v1/analytics/overview', ({ request }) => {
    scenario.protectedCalls++
    const auth = request.headers.get('authorization') ?? ''
    if (!auth.includes('access-for-org-a') || scenario.protectedCalls <= 3) {
      return problem(401, 'auth.unauthorized', 'Unauthorized')
    }
    return HttpResponse.json({ ok: true, correlation: request.headers.get('x-correlation-id') })
  }),
]

export const server = setupServer(...handlers)
