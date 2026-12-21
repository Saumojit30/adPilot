<script setup lang="ts">
import { RouterLink } from 'vue-router'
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
      Head to the <RouterLink to="/dashboard">dashboard</RouterLink> for KPIs, trends and channel
      breakdown, <RouterLink to="/campaigns">campaigns</RouterLink> for the sortable campaign table,
      or <RouterLink to="/alerts">alerts</RouterLink> for detected anomalies. AI reports arrive in
      T14 — the placeholders in the sidebar name their delivering task rather than showing fake
      data.
    </p>
    <p class="muted">
      Permissions in this organization: {{ auth.permissions.join(', ') || 'none' }}
    </p>
  </section>
</template>
