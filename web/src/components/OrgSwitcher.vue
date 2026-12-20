<script setup lang="ts">
import { ref } from 'vue'
import { useRouter } from 'vue-router'
import { ApiProblem } from '../api/client'
import { useAuthStore } from '../stores/auth'

const auth = useAuthStore()
const router = useRouter()
const error = ref<string | null>(null)
const switching = ref(false)

async function onChange(event: Event) {
  const select = event.target as HTMLSelectElement
  const organizationId = select.value
  if (organizationId === '__create__') {
    select.value = auth.activeOrganization?.id ?? ''
    await router.push('/create-organization')
    return
  }
  if (organizationId === auth.activeOrganization?.id) return
  switching.value = true
  error.value = null
  try {
    await auth.switchOrganization(organizationId)
  } catch (e) {
    // Stale membership (removed since login): keep the session,
    // surface the problem, refresh /me so the switcher corrects.
    error.value = e instanceof ApiProblem ? (e.detail ?? e.message) : 'Switch failed'
    select.value = auth.activeOrganization?.id ?? ''
    await auth.fetchMe().catch(() => undefined)
  } finally {
    switching.value = false
  }
}
</script>

<template>
  <div class="switcher">
    <label for="org-switcher" class="muted">Organization</label>
    <select
      id="org-switcher"
      :value="auth.activeOrganization?.id ?? ''"
      :disabled="switching"
      @change="onChange"
    >
      <option v-for="m in auth.memberships" :key="m.organizationId" :value="m.organizationId">
        {{ m.name }} ({{ m.role }})
      </option>
      <option value="__create__">+ Create organization</option>
    </select>
    <p v-if="error" class="error" role="alert">{{ error }}</p>
  </div>
</template>

<style scoped>
.switcher label {
  display: block;
  font-size: 12px;
  text-transform: uppercase;
  letter-spacing: 0.04em;
  margin-bottom: 4px;
}
.switcher select {
  width: 100%;
  padding: 9px 10px;
  border: 1px solid var(--border);
  border-radius: var(--radius);
  background: var(--surface);
  color: var(--text);
  font: inherit;
}
.switcher .error {
  color: var(--danger);
  font-size: 13px;
}
</style>
