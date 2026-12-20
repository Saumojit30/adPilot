import { defineStore } from 'pinia'
import { ApiProblem, apiRequest, registerSessionHooks, refreshOnce } from '../api/client'
import type {
  ActiveOrganizationDto,
  AuthResponse,
  CreateOrganizationResponse,
  MeResponse,
  MembershipDto,
  UserDto,
} from '../api/types'

// Session handling (T8 design §4, decision 1): access token
// memory-only in this store; refresh token in sessionStorage (dies
// with the tab; XSS can still read it — stated plainly in design —
// rotation + reuse-revocation bounds a stolen token's life).
// Tokens are never logged.

const REFRESH_KEY = 'adpilot.refreshToken'

interface AuthState {
  accessToken: string | null
  user: UserDto | null
  activeOrganization: ActiveOrganizationDto | null
  memberships: MembershipDto[]
  permissions: string[]
  bootstrapped: boolean
  sessionExpiredNotice: boolean
  /** Bumped on org switch so org-scoped views remount (US-1). */
  orgEpoch: number
}

let bootstrapPromise: Promise<void> | null = null
let proactiveTimer: ReturnType<typeof setTimeout> | null = null

export const useAuthStore = defineStore('auth', {
  state: (): AuthState => ({
    accessToken: null,
    user: null,
    activeOrganization: null,
    memberships: [],
    permissions: [],
    bootstrapped: false,
    sessionExpiredNotice: false,
    orgEpoch: 0,
  }),
  getters: {
    isAuthenticated: (s) => s.accessToken !== null,
    hasOrganization: (s) => s.activeOrganization !== null,
    orgKey: (s) => `${s.activeOrganization?.id ?? 'none'}:${s.orgEpoch}`,
  },
  actions: {
    /** Wire the API client hooks; called once from main.ts. */
    initClientHooks(onExpired: () => void) {
      registerSessionHooks({
        getAccessToken: () => this.accessToken,
        refresh: () => this.performRefresh(),
        onSessionExpired: () => {
          this.clearSession()
          this.sessionExpiredNotice = true
          onExpired()
        },
      })
    },

    storedRefreshToken(): string | null {
      try {
        return sessionStorage.getItem(REFRESH_KEY)
      } catch {
        return null
      }
    },

    applyAuth(response: AuthResponse) {
      this.accessToken = response.accessToken
      this.user = response.user
      this.activeOrganization = response.activeOrganization
      this.memberships = response.memberships
      this.permissions = response.permissions
      this.sessionExpiredNotice = false
      try {
        sessionStorage.setItem(REFRESH_KEY, response.refreshToken)
      } catch {
        // Storage unavailable: session lives in memory only.
      }
      this.scheduleProactiveRefresh(response.expiresInSeconds)
    },

    scheduleProactiveRefresh(expiresInSeconds: number) {
      if (proactiveTimer) clearTimeout(proactiveTimer)
      // Refresh at ~80% of the access-token lifetime (design §4).
      const delayMs = Math.max(1_000, expiresInSeconds * 0.8 * 1_000)
      proactiveTimer = setTimeout(() => {
        void refreshOnce()
      }, delayMs)
    },

    async login(email: string, password: string) {
      const response = await apiRequest<AuthResponse>('/auth/login', {
        method: 'POST',
        body: { email, password },
      })
      this.applyAuth(response)
    },

    async register(email: string, password: string, displayName: string) {
      await apiRequest('/auth/register', {
        method: 'POST',
        body: { email, password, displayName },
      })
      await this.login(email, password)
    },

    async createOrganization(name: string, reportingCurrency: string, sensitivity: string) {
      const response = await apiRequest<CreateOrganizationResponse>('/organizations', {
        method: 'POST',
        body: { name, reportingCurrency, sensitivity },
      })
      this.applyAuth(response)
      this.orgEpoch++
    },

    /**
     * Switch organization (FR-1.4): the single allow-listed
     * tenant-naming request. Replaces the token pair, re-fetches /me,
     * and bumps orgEpoch so every org-scoped view remounts — no
     * previous-org data can render under the new org (US-1).
     */
    async switchOrganization(organizationId: string) {
      const refreshToken = this.storedRefreshToken()
      const response = await apiRequest<AuthResponse>('/auth/switch-organization', {
        method: 'POST',
        body: { organizationId, refreshToken },
      })
      this.applyAuth(response)
      this.orgEpoch++
      await this.fetchMe().catch(() => undefined)
    },

    async fetchMe() {
      const me = await apiRequest<MeResponse>('/me')
      this.user = me.user
      this.activeOrganization = me.activeOrganization
      this.memberships = me.memberships
      this.permissions = me.permissions
    },

    /** Raw refresh used by the client's single-flight queue. */
    async performRefresh(): Promise<boolean> {
      const refreshToken = this.storedRefreshToken()
      if (!refreshToken) return false
      try {
        const response = await apiRequest<AuthResponse>('/auth/refresh', {
          method: 'POST',
          body: { refreshToken },
        })
        this.applyAuth(response)
        return true
      } catch (error) {
        if (error instanceof ApiProblem && (error.status === 401 || error.status === 403)) {
          this.clearSession()
          this.sessionExpiredNotice = true
        }
        return false
      }
    },

    /**
     * Bootstrap before first guard resolution (design §3): a stored
     * refresh token restores the session without a login-page flash.
     */
    ensureBootstrapped(): Promise<void> {
      bootstrapPromise ??= (async () => {
        if (this.storedRefreshToken()) {
          const ok = await refreshOnce()
          if (ok) await this.fetchMe().catch(() => undefined)
        }
        this.bootstrapped = true
      })()
      return bootstrapPromise
    },

    async logout() {
      const refreshToken = this.storedRefreshToken()
      try {
        if (refreshToken) {
          await apiRequest('/auth/logout', { method: 'POST', body: { refreshToken } })
        }
      } catch {
        // Server revocation is idempotent; local clear happens anyway.
      } finally {
        this.clearSession()
      }
    },

    clearSession() {
      this.accessToken = null
      this.user = null
      this.activeOrganization = null
      this.memberships = []
      this.permissions = []
      this.orgEpoch++
      if (proactiveTimer) clearTimeout(proactiveTimer)
      proactiveTimer = null
      try {
        sessionStorage.removeItem(REFRESH_KEY)
      } catch {
        // ignore
      }
    },
  },
})
