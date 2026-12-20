<script setup lang="ts">
import type { ApiProblem } from '../api/client'

defineProps<{ problem: ApiProblem | Error }>()
defineEmits<{ retry: [] }>()
</script>

<template>
  <div class="card" role="alert">
    <h2>{{ problem.message }}</h2>
    <p v-if="'detail' in problem && problem.detail" class="muted">{{ problem.detail }}</p>
    <p v-if="'correlationId' in problem && problem.correlationId" class="muted">
      Correlation ID: <code>{{ problem.correlationId }}</code>
    </p>
    <button class="btn" @click="$emit('retry')">Retry</button>
  </div>
</template>
