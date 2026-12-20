<script setup lang="ts">
defineProps<{ title: string; message?: string | undefined }>()
</script>

<template>
  <div class="card empty">
    <h2>{{ title }}</h2>
    <p v-if="message" class="muted">{{ message }}</p>
    <slot />
  </div>
</template>

<style scoped>
.empty {
  text-align: center;
  padding: 48px 24px;
}
</style>
