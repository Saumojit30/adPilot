import { defineStore } from 'pinia'
import { apiRequest } from '../api/client'
import type { AnomalyDto, PagedResponse } from '../api/types'
import { useAuthStore } from './auth'

// Open-alert count for the nav badge (T11 design §6, decision 1):
// fetched on shell mount, org switch, route change, and after any
// lifecycle action — no polling (alerts are daily-cadence). The store
// holds a count only, never alert rows. Org epoch bump clears before
// refetch so no cross-org count can flash (T8 purge rule); failure is
// silent — the nav must never break on a count fetch.

interface AlertsState {
  openCount: number | null
}

let sequence = 0

export const useAlertsStore = defineStore('alerts', {
  state: (): AlertsState => ({ openCount: null }),
  actions: {
    clear() {
      sequence++
      this.openCount = null
    },

    async refresh(): Promise<void> {
      const auth = useAuthStore()
      if (!auth.hasOrganization || !auth.permissions.includes('anomalies.read')) {
        this.clear()
        return
      }
      const mySequence = ++sequence
      const epoch = auth.orgEpoch
      try {
        const page = await apiRequest<PagedResponse<AnomalyDto>>(
          '/anomalies?status=Open&page=1&pageSize=1',
        )
        // Superseded by a newer refresh or an org switch: drop stale.
        if (mySequence !== sequence || epoch !== auth.orgEpoch) return
        this.openCount = page.total
      } catch {
        // Silent: keep the last known count (null after org switch);
        // the next refresh trigger retries.
      }
    },
  },
})
