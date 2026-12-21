<script setup lang="ts">
import { computed, watch } from 'vue'
import { RouterLink } from 'vue-router'
import type { AnomalyDto, PagedResponse } from '../api/types'
import { useFetch } from '../composables/useFetch'
import { metricLabel } from '../lib/alerts'
import { useAlertsStore } from '../stores/alerts'
import { useAuthStore } from '../stores/auth'

// Dashboard alert summary (T11 decision 4): open/high counts + latest
// open alert, linking to /alerts. Hidden entirely at zero open or
// without anomalies.read; a summary, not a second alerts UI — no
// actions here. Counts come from the list endpoint totals only.
const auth = useAuthStore()
const alertsStore = useAlertsStore()
const canRead = computed(() => auth.permissions.includes('anomalies.read'))

const open = useFetch<PagedResponse<AnomalyDto>>(() =>
  canRead.value ? '/anomalies?status=Open&page=1&pageSize=1' : null,
)
const high = useFetch<PagedResponse<AnomalyDto>>(() =>
  canRead.value ? '/anomalies?status=Open&severity=High&page=1&pageSize=1' : null,
)

const openCount = computed(() => open.data.value?.total ?? 0)
const highCount = computed(() => high.data.value?.total ?? 0)
const latest = computed(() => open.data.value?.items[0] ?? null)
const visible = computed(() => canRead.value && openCount.value > 0)

// Share the count with the nav badge (same endpoint, deduped).
watch(openCount, (count) => {
  if (open.data.value) alertsStore.openCount = count
})
</script>

<template>
  <section v-if="visible" class="card alerts-summary" aria-label="Open alerts summary">
    <div class="summary-head">
      <h2>Alerts</h2>
      <RouterLink to="/alerts">View alerts</RouterLink>
    </div>
    <p class="counts">
      <strong>{{ openCount }} open</strong>
      <span v-if="highCount > 0" class="high"> · {{ highCount }} high severity</span>
    </p>
    <p v-if="latest" class="muted latest">
      Latest: {{ latest.campaignName }} {{ metricLabel(latest.metric) }} —
      {{ latest.explanation }}
    </p>
  </section>
</template>

<style scoped>
.alerts-summary {
  margin-bottom: 16px;
}
.summary-head {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 12px;
}
.summary-head h2 {
  margin: 0;
}
.counts {
  margin: 8px 0 4px;
}
.high {
  color: var(--danger);
  font-weight: 600;
}
.latest {
  margin: 0;
}
</style>
