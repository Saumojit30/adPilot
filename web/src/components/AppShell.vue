<script setup lang="ts">
import { computed, ref } from 'vue'
import { RouterLink, RouterView, useRoute, useRouter } from 'vue-router'
import { visibleNavItems } from '../lib/nav'
import { useAuthStore } from '../stores/auth'
import OrgSwitcher from './OrgSwitcher.vue'

const auth = useAuthStore()
const route = useRoute()
const router = useRouter()
const navOpen = ref(false)

// Permission-driven nav: hiding is UX only, never security (FR-1.5).
const navItems = computed(() => visibleNavItems(auth.permissions))

function toggleTheme() {
  const root = document.documentElement
  const next = root.dataset.theme === 'dark' ? 'light' : 'dark'
  root.dataset.theme = next
  try {
    localStorage.setItem('adpilot.theme', next)
  } catch {
    // UI preference only; ignore storage failures.
  }
}

async function logout() {
  await auth.logout()
  await router.push('/login')
}
</script>

<template>
  <div class="shell">
    <aside class="sidebar" :class="{ open: navOpen }">
      <div class="brand">AdPilot</div>
      <OrgSwitcher />
      <nav aria-label="Primary">
        <RouterLink to="/" class="nav-item" :aria-current="route.path === '/' ? 'page' : undefined">
          Home
        </RouterLink>
        <RouterLink
          v-for="item in navItems"
          :key="item.to"
          :to="item.to"
          class="nav-item"
          :aria-current="route.path === item.to ? 'page' : undefined"
        >
          {{ item.label }}
        </RouterLink>
      </nav>
      <div class="sidebar-footer">
        <p class="user">
          {{ auth.user?.displayName }}
          <span v-if="auth.activeOrganization" class="role-badge">
            {{ auth.activeOrganization.role }}
          </span>
        </p>
        <p class="muted small">{{ auth.user?.email }}</p>
        <div class="footer-actions">
          <button class="btn" @click="toggleTheme">Theme</button>
          <button class="btn" @click="logout">Log out</button>
        </div>
      </div>
    </aside>
    <div class="content">
      <button class="btn menu-button" :aria-expanded="navOpen" @click="navOpen = !navOpen">
        Menu
      </button>
      <main>
        <!-- Keyed by org: switching remounts the page so no
             previous-org data can render (US-1). -->
        <RouterView :key="auth.orgKey" />
      </main>
    </div>
  </div>
</template>

<style scoped>
.shell {
  display: flex;
  min-height: 100vh;
}
.sidebar {
  width: 264px;
  flex-shrink: 0;
  padding: 20px 16px;
  background: var(--surface);
  border-right: 1px solid var(--border);
  display: flex;
  flex-direction: column;
  gap: 20px;
}
.brand {
  font-size: 20px;
  font-weight: 700;
}
nav {
  display: grid;
  gap: 4px;
}
.nav-item {
  padding: 9px 12px;
  border-radius: var(--radius);
  color: var(--text);
  text-decoration: none;
}
.nav-item:hover {
  background: var(--surface-2);
}
.nav-item[aria-current='page'] {
  background: var(--surface-2);
  font-weight: 600;
}
.sidebar-footer {
  margin-top: auto;
}
.user {
  margin: 0;
  font-weight: 600;
}
.role-badge {
  font-size: 12px;
  background: var(--surface-2);
  border: 1px solid var(--border);
  border-radius: 999px;
  padding: 1px 8px;
  margin-left: 6px;
}
.small {
  font-size: 13px;
  margin: 2px 0 12px;
}
.footer-actions {
  display: flex;
  gap: 8px;
}
.content {
  flex: 1;
  padding: 32px;
  min-width: 0;
}
.menu-button {
  display: none;
  margin-bottom: 16px;
}
@media (max-width: 860px) {
  .shell {
    flex-direction: column;
  }
  .sidebar {
    width: 100%;
    display: none;
    border-right: none;
    border-bottom: 1px solid var(--border);
  }
  .sidebar.open {
    display: flex;
  }
  .menu-button {
    display: inline-flex;
  }
  .content {
    padding: 20px;
  }
}
</style>
