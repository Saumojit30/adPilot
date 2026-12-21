import { onBeforeUnmount, ref, watch, type Ref } from 'vue'
import { ApiProblem, apiRequest } from '../api/client'
import { useAuthStore } from '../stores/auth'

// Data layer (T9 design §8): per-page composables over the T8 typed
// client. No client aggregate cache (decision 6 — T7 Redis is the
// cache); identical in-flight requests dedupe only. A monotonic
// sequence guard drops out-of-order/superseded responses so they can
// never overwrite newer state. Org epoch change refetches (T8 purge;
// views also remount by orgKey).
//
// The shared in-flight request deliberately carries NO caller
// AbortSignal (bugfix 2026-12-21, CI 50802383947): dedupe means the
// promise is shared across composable instances, so tying it to the
// first caller's signal let that instance's unmount abort reject the
// request for every later instance too — data stayed null with the
// AbortError suppressed, and each reload repeated the pattern.
// Stale-result protection is the sequence guard's job, not abort's;
// these are idempotent GETs, so letting a shared request finish
// server-side after its last waiter leaves is harmless.

export interface FetchState<T> {
  data: Ref<T | null>
  error: Ref<ApiProblem | Error | null>
  loading: Ref<boolean>
  /** True while refetching with previous data still visible. */
  updating: Ref<boolean>
  reload: () => Promise<void>
}

const inFlight = new Map<string, Promise<unknown>>()

/** In-flight dedupe only — nothing is cached past settlement. */
export function dedupedRequest<T>(path: string): Promise<T> {
  const existing = inFlight.get(path)
  if (existing) return existing as Promise<T>
  const promise = apiRequest<T>(path).finally(() => {
    if (inFlight.get(path) === promise) inFlight.delete(path)
  })
  inFlight.set(path, promise)
  return promise
}

/**
 * Fetch `path()` reactively: refetches when the path changes or the
 * org epoch bumps; null path means "not ready" (no request).
 */
export function useFetch<T>(path: () => string | null): FetchState<T> {
  const auth = useAuthStore()
  const data = ref<T | null>(null) as Ref<T | null>
  const error = ref<ApiProblem | Error | null>(null)
  const loading = ref(false)
  const updating = ref(false)
  let sequence = 0

  async function load(): Promise<void> {
    const current = path()
    if (current === null) return
    const mySequence = ++sequence
    if (data.value === null) loading.value = true
    else updating.value = true
    try {
      const result = await dedupedRequest<T>(current)
      if (mySequence !== sequence) return // superseded; drop stale
      data.value = result
      error.value = null
    } catch (e) {
      if (mySequence !== sequence) return
      if (e instanceof DOMException && e.name === 'AbortError') return
      error.value = e instanceof Error ? e : new Error('Request failed')
    } finally {
      if (mySequence === sequence) {
        loading.value = false
        updating.value = false
      }
    }
  }

  watch([path, () => auth.orgEpoch], () => void load(), { immediate: true })
  onBeforeUnmount(() => {
    sequence++
  })

  return { data, error, loading, updating, reload: load }
}

export function queryString(params: Record<string, string | number | undefined>): string {
  const search = new URLSearchParams()
  for (const [key, value] of Object.entries(params)) {
    if (value !== undefined && value !== '') search.set(key, String(value))
  }
  const text = search.toString()
  return text ? `?${text}` : ''
}
