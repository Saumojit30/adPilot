<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import {
  isValidRange,
  matchingPreset,
  presetRange,
  RANGE_PRESETS,
  type DateRange,
} from '../lib/range'

// Presets 7/30/60 + custom (decision 2), ending yesterday UTC.
// Emits explicit from/to always; the parent owns URL state.
const props = defineProps<{ range: DateRange }>()
const emit = defineEmits<{ change: [range: DateRange] }>()

const activePreset = computed(() => matchingPreset(props.range))
const customFrom = ref(props.range.from)
const customTo = ref(props.range.to)
const customError = ref<string | null>(null)

watch(
  () => props.range,
  (range) => {
    customFrom.value = range.from
    customTo.value = range.to
  },
)

function applyPreset(days: number) {
  customError.value = null
  emit('change', presetRange(days))
}

function applyCustom() {
  const next = { from: customFrom.value, to: customTo.value }
  if (!isValidRange(next)) {
    customError.value = 'Enter a valid range of at most 366 days.'
    return
  }
  customError.value = null
  emit('change', next)
}
</script>

<template>
  <div class="range-picker">
    <div class="presets" role="group" aria-label="Date range presets">
      <button
        v-for="days in RANGE_PRESETS"
        :key="days"
        type="button"
        class="btn preset"
        :class="{ active: activePreset === days }"
        :aria-pressed="activePreset === days"
        @click="applyPreset(days)"
      >
        Last {{ days }} days
      </button>
    </div>
    <form class="custom" @submit.prevent="applyCustom">
      <label>
        From
        <input v-model="customFrom" type="date" required />
      </label>
      <label>
        To
        <input v-model="customTo" type="date" required />
      </label>
      <button type="submit" class="btn">Apply</button>
    </form>
    <p v-if="customError" class="error" role="alert">{{ customError }}</p>
  </div>
</template>

<style scoped>
.range-picker {
  display: flex;
  flex-wrap: wrap;
  gap: 12px;
  align-items: end;
  margin-bottom: 20px;
}
.presets {
  display: flex;
  gap: 6px;
}
.preset.active {
  background: var(--accent);
  color: var(--accent-text);
  border-color: transparent;
}
.custom {
  display: flex;
  gap: 8px;
  align-items: end;
}
.custom label {
  display: grid;
  gap: 4px;
  font-size: 13px;
  font-weight: 600;
}
.custom input {
  padding: 8px 10px;
  border: 1px solid var(--border);
  border-radius: var(--radius);
  background: var(--surface);
  color: var(--text);
  font: inherit;
}
.error {
  color: var(--danger);
  margin: 0;
  width: 100%;
}
</style>
