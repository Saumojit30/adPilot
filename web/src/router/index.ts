import { createRouter, createWebHistory, type RouteRecordRaw } from 'vue-router'
import AppShell from '../components/AppShell.vue'
import { useAuthStore } from '../stores/auth'
import { guardDecision, sessionState, type RouteAccess } from './guards'

declare module 'vue-router' {
  interface RouteMeta {
    access: RouteAccess
  }
}

const placeholder = (title: string, task: string) => ({
  component: () => import('../views/PlaceholderView.vue'),
  props: { title, task },
})

const routes: RouteRecordRaw[] = [
  {
    path: '/login',
    component: () => import('../views/LoginView.vue'),
    meta: { access: 'guest-only' },
  },
  {
    path: '/register',
    component: () => import('../views/RegisterView.vue'),
    meta: { access: 'guest-only' },
  },
  {
    path: '/create-organization',
    component: () => import('../views/CreateOrganizationView.vue'),
    meta: { access: 'auth' },
  },
  {
    path: '/',
    component: AppShell,
    meta: { access: 'auth-org' },
    children: [
      { path: '', component: () => import('../views/HomeView.vue'), meta: { access: 'auth-org' } },
      {
        path: 'dashboard',
        component: () => import('../views/DashboardView.vue'),
        meta: { access: 'auth-org' },
      },
      {
        path: 'campaigns',
        component: () => import('../views/CampaignsView.vue'),
        meta: { access: 'auth-org' },
      },
      {
        path: 'campaigns/:id',
        component: () => import('../views/CampaignDetailView.vue'),
        meta: { access: 'auth-org' },
      },
      {
        path: 'alerts',
        component: () => import('../views/AlertsView.vue'),
        meta: { access: 'auth-org' },
      },
      {
        path: 'reports',
        component: () => import('../views/ReportsView.vue'),
        meta: { access: 'auth-org' },
      },
      {
        path: 'reports/:id',
        component: () => import('../views/ReportDetailView.vue'),
        meta: { access: 'auth-org' },
      },
      {
        path: 'simulator',
        component: () => import('../views/SimulatorView.vue'),
        meta: { access: 'auth-org' },
      },
      {
        path: 'ad-accounts',
        component: () => import('../views/AdAccountsView.vue'),
        meta: { access: 'auth-org' },
      },
      { path: 'members', ...placeholder('Members', 'a later task'), meta: { access: 'auth-org' } },
      { path: 'audit', ...placeholder('Audit log', 'a later task'), meta: { access: 'auth-org' } },
    ],
  },
  {
    path: '/:pathMatch(.*)*',
    component: () => import('../views/NotFoundView.vue'),
    meta: { access: 'public' },
  },
]

export const router = createRouter({
  history: createWebHistory(),
  routes,
})

router.beforeEach(async (to) => {
  const auth = useAuthStore()
  // Bootstrap (stored refresh + /me) before first guard resolution so
  // a reload does not flash the login page (design §3).
  await auth.ensureBootstrapped()
  const decision = guardDecision(
    to.meta.access ?? 'public',
    sessionState(auth.isAuthenticated, auth.hasOrganization),
  )
  return decision.action === 'allow' ? true : { path: decision.to }
})
