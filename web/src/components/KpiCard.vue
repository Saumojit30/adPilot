<script setup lang="ts">
import { computed } from 'vue'
import type { MetricChangeDto } from '../api/types'
import { changeDisplay } from '../lib/format'

// KPI card (FR-4.1, design §5): value + previous + changePct, all
// formatted from API strings by the parent-supplied formatter; null
// ratio/change renders an em dash, never 0 or infinity. Colour
// semantics per decision 4 via changeDisplay.
const props = defineProps<{
  label: string
  change: MetricChangeDto
  kind: 'spend' | 'conversions' | 'roas' | 'cpa'
  format: (value: MetricChangeDto['value']) => string
  nullTitle?: string
}>()

const display = computed(() => changeDisplay(props.change.changePct, props.kind))
const valueText = computed(() => props.format(props.change.value))
const previousText = computed(() => props.format(props.change.previous))
</script>

<template>
  <section class="card kpi" :aria-label="label">
    <h3>{{ label }}</h3>
    <p class="value" :title="change.value === null ? nullTitle : valueText">{{ valueText }}</p>
    <p class="change">
      <span class="badge" :class="display.tone" :data-direction="display.direction">
        {{ display.label }}
      </span>
      <span class="muted">vs {{ previousText }} previous</span>
    </p>
  </section>
</template>

<style scoped>
.kpi {
  padding: 18px 20px;
}
.kpi h3 {
  margin: 0 0 6px;
  font-size: 13px;
  text-transform: uppercase;
  letter-spacing: 0.04em;
  color: var(--muted);
}
.value {
  margin: 0;
  font-size: 28px;
  font-weight: 700;
  overflow-wrap: anywhere;
}
.change {
  margin: 8px 0 0;
  display: flex;
  gap: 8px;
  align-items: center;
  flex-wrap: wrap;
  font-size: 13px;
}
.badge {
  font-weight: 600;
  padding: 1px 8px;
  border-radius: 999px;
  background: var(--surface-2);
  color: var(--muted);
}
.badge.positive {
  color: var(--success);
}
.badge.negative {
  color: var(--danger);
}
</style>
