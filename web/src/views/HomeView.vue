<script setup lang="ts">
import PageHeader from '../components/PageHeader.vue'
import { useAuthStore } from '../stores/auth'

const auth = useAuthStore()
</script>

<template>
  <PageHeader
    :title="auth.activeOrganization?.name ?? 'AdPilot'"
    :subtitle="`Signed in as ${auth.user?.displayName} (${auth.activeOrganization?.role})`"
  />
  <section class="card">
    <h2>Workspace ready</h2>
    <p class="muted">
      The shell is live: session, organization switching and permission-aware navigation. Dashboard
      charts arrive in T9, alerts in T11 and AI reports in T14 — the placeholders in the sidebar
      name their delivering task rather than showing fake data.
    </p>
    <p class="muted">
      Permissions in this organization: {{ auth.permissions.join(', ') || 'none' }}
    </p>
  </section>
</template>
