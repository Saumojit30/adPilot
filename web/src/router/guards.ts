// Pure guard decision function (T8 design §3), unit-tested without
// mounting the router. Session states mirror the API: anonymous /
// authenticated-no-org (403 tenant.forbidden territory) /
// authenticated-with-org.

export type SessionState = 'anonymous' | 'no-org' | 'with-org'
export type RouteAccess = 'guest-only' | 'auth' | 'auth-org' | 'public'

export type GuardDecision = { action: 'allow' } | { action: 'redirect'; to: string }

export function sessionState(isAuthenticated: boolean, hasOrganization: boolean): SessionState {
  if (!isAuthenticated) return 'anonymous'
  return hasOrganization ? 'with-org' : 'no-org'
}

export function guardDecision(access: RouteAccess, state: SessionState): GuardDecision {
  switch (access) {
    case 'public':
      return { action: 'allow' }
    case 'guest-only':
      if (state === 'anonymous') return { action: 'allow' }
      return { action: 'redirect', to: state === 'with-org' ? '/' : '/create-organization' }
    case 'auth':
      return state === 'anonymous' ? { action: 'redirect', to: '/login' } : { action: 'allow' }
    case 'auth-org':
      if (state === 'anonymous') return { action: 'redirect', to: '/login' }
      if (state === 'no-org') return { action: 'redirect', to: '/create-organization' }
      return { action: 'allow' }
  }
}
