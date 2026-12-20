<script setup lang="ts">
defineProps<{ pending?: boolean; disabled?: boolean }>()
</script>

<template>
  <button type="submit" class="btn primary" :disabled="pending || disabled">
    <span v-if="pending" aria-hidden="true">…</span>
    <slot />
  </button>
</template>
