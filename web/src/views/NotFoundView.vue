<script setup lang="ts">
import { RouterLink } from 'vue-router'
import EmptyState from '../components/EmptyState.vue'
</script>

<template>
  <main class="not-found">
    <EmptyState title="Page not found" message="That route does not exist.">
      <RouterLink class="btn primary" to="/">Back to home</RouterLink>
    </EmptyState>
  </main>
</template>

<style scoped>
.not-found {
  padding: 48px 24px;
  max-width: 640px;
  margin: 0 auto;
}
</style>
