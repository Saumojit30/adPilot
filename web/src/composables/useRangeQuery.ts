import { computed } from 'vue'
import { useRoute, useRouter, type LocationQueryRaw } from 'vue-router'
import { rangeFromQuery, type DateRange } from '../lib/range'

// URL query range state (decision 3): from/to live in the query so
// links share, refresh keeps the view, and navigating between pages
// carries the range. Invalid values fall back to the default preset
// and the URL is corrected (design §3) — never a broken page.

export function useRangeQuery() {
  const route = useRoute()
  const router = useRouter()

  const parsed = computed(() => rangeFromQuery(route.query))
  const range = computed<DateRange>(() => parsed.value.range)

  // Correct an invalid/partial query in place, preserving other keys.
  if (parsed.value.corrected) {
    void router.replace({
      query: { ...route.query, from: range.value.from, to: range.value.to },
    })
  }

  function setQuery(patch: LocationQueryRaw): void {
    const query: LocationQueryRaw = { ...route.query, ...patch }
    for (const key of Object.keys(query)) {
      if (query[key] === undefined || query[key] === '') delete query[key]
    }
    void router.replace({ query })
  }

  function setRange(next: DateRange): void {
    setQuery({ from: next.from, to: next.to })
  }

  /** Link target carrying the current range to another page. */
  function withRange(path: string): { path: string; query: LocationQueryRaw } {
    return { path, query: { from: range.value.from, to: range.value.to } }
  }

  return { range, setRange, setQuery, withRange }
}
