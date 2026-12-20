<template>
  <div class="skeleton" role="status" aria-label="Loading">
    <div class="bar" style="width: 40%" />
    <div class="bar" style="width: 80%" />
    <div class="bar" style="width: 65%" />
  </div>
</template>

<style scoped>
.skeleton {
  display: grid;
  gap: 12px;
  padding: 24px;
}
.bar {
  height: 16px;
  border-radius: 6px;
  background: var(--surface-2);
}
</style>
