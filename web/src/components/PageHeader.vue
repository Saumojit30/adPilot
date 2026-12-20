<script setup lang="ts">
defineProps<{ title: string; subtitle?: string | undefined }>()
</script>

<template>
  <header class="page-header">
    <h1>{{ title }}</h1>
    <p v-if="subtitle" class="muted">{{ subtitle }}</p>
  </header>
</template>

<style scoped>
.page-header {
  margin-bottom: 24px;
}
.page-header h1 {
  margin: 0 0 4px;
  font-size: 26px;
}
.page-header p {
  margin: 0;
}
</style>
