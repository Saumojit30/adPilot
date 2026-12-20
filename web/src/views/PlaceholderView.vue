<script setup lang="ts">
import EmptyState from '../components/EmptyState.vue'
import PageHeader from '../components/PageHeader.vue'

defineProps<{ title: string; task: string }>()
</script>

<template>
  <PageHeader :title="title" />
  <EmptyState
    :title="`${title} arrives in ${task}`"
    message="This placeholder proves routing, guards and org context. No fake data is shown."
  />
</template>
