// Typed fetch wrapper (T8 design §6). Same-origin /api/v1 always;
// bearer injection, correlation id, RFC 9457 problem parsing, and
// single-flight refresh with queued 401 retry-once (§4) — the server
// rotates refresh tokens and revokes the chain on reuse (T2), so
// concurrent refreshes must never happen.

export class ApiProblem extends Error {
  readonly status: number
  readonly code: string
  readonly detail: string | undefined
  readonly errors: Record<string, string[]> | undefined
  readonly correlationId: string | undefined

  constructor(init: {
    status: number
    code: string
    title: string
    detail?: string
    errors?: Record<string, string[]>
    correlationId?: string
  }) {
    super(init.title)
    this.name = 'ApiProblem'
    this.status = init.status
    this.code = init.code
    this.detail = init.detail
    this.errors = init.errors
    this.correlationId = init.correlationId
  }
}

interface SessionHooks {
  getAccessToken: () => string | null
  /** Performs the refresh; resolves true when a new pair is stored. */
  refresh: () => Promise<boolean>
  onSessionExpired: () => void
}

let hooks: SessionHooks | null = null
export function registerSessionHooks(h: SessionHooks): void {
  hooks = h
}

// Single-flight: one in-flight refresh; concurrent 401s queue behind
// it and each retries exactly once with the new access token.
let refreshInFlight: Promise<boolean> | null = null
export function refreshOnce(): Promise<boolean> {
  if (!hooks) return Promise.resolve(false)
  refreshInFlight ??= hooks
    .refresh()
    .catch(() => false)
    .finally(() => {
      refreshInFlight = null
    })
  return refreshInFlight
}

const NO_RETRY_PATHS = ['/auth/login', '/auth/register', '/auth/refresh']

export interface RequestOptions {
  method?: string
  body?: unknown
  /** AbortSignal for composable cancellation (T9 design §8). */
  signal?: AbortSignal
}

export async function apiRequest<T>(path: string, options: RequestOptions = {}): Promise<T> {
  return request<T>(path, options, true)
}

async function request<T>(path: string, options: RequestOptions, mayRetry: boolean): Promise<T> {
  const headers: Record<string, string> = {
    'X-Correlation-Id': crypto.randomUUID(),
  }
  const token = hooks?.getAccessToken()
  if (token) headers.Authorization = `Bearer ${token}`
  let body: string | undefined
  if (options.body !== undefined) {
    headers['Content-Type'] = 'application/json'
    body = JSON.stringify(options.body)
  }

  const response = await fetch(`/api/v1${path}`, {
    method: options.method ?? 'GET',
    headers,
    ...(body !== undefined ? { body } : {}),
    ...(options.signal ? { signal: options.signal } : {}),
  })

  if (response.status === 204) return undefined as T

  const text = await response.text()
  const json: unknown = text ? safeParse(text) : undefined

  if (response.ok) return json as T

  const problem = toProblem(response.status, json)

  const canRefresh =
    mayRetry &&
    problem.status === 401 &&
    problem.code === 'auth.unauthorized' &&
    !NO_RETRY_PATHS.includes(path)
  if (canRefresh) {
    const refreshed = await refreshOnce()
    if (refreshed) return request<T>(path, options, false)
    hooks?.onSessionExpired()
  }
  throw problem
}

function safeParse(text: string): unknown {
  try {
    return JSON.parse(text)
  } catch {
    return undefined
  }
}

function toProblem(status: number, json: unknown): ApiProblem {
  const p = (json ?? {}) as Record<string, unknown>
  return new ApiProblem({
    status,
    code: typeof p.code === 'string' ? p.code : 'http.error',
    title: typeof p.title === 'string' ? p.title : `Request failed (${status})`,
    ...(typeof p.detail === 'string' ? { detail: p.detail } : {}),
    ...(isFieldErrors(p.errors) ? { errors: p.errors } : {}),
    ...(typeof p.correlationId === 'string' ? { correlationId: p.correlationId } : {}),
  })
}

function isFieldErrors(v: unknown): v is Record<string, string[]> {
  return (
    typeof v === 'object' &&
    v !== null &&
    Object.values(v).every((x) => Array.isArray(x) && x.every((y) => typeof y === 'string'))
  )
}

/**
 * Authenticated text download (T14 report export): same bearer +
 * single-flight refresh retry as apiRequest, but returns the raw
 * body text instead of parsed JSON.
 */
export async function apiRequestText(path: string): Promise<string> {
  const attempt = async (): Promise<Response> => {
    const headers: Record<string, string> = {
      'X-Correlation-Id': crypto.randomUUID(),
    }
    const token = hooks?.getAccessToken()
    if (token) headers.Authorization = `Bearer ${token}`
    return fetch(`/api/v1${path}`, { headers })
  }
  let response = await attempt()
  if (response.status === 401 && (await refreshOnce())) {
    response = await attempt()
  }
  const text = await response.text()
  if (!response.ok) {
    throw toProblem(response.status, text ? safeParse(text) : undefined)
  }
  return text
}
