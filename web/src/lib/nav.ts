// Permission-driven navigation (T8 design §5). Hiding is UX only —
// every permission remains enforced server-side (FR-1.5). No client
// code branches on role names for authorization; the server sends
// permissions[] (decision 6) and this list merely renders by them.

export interface NavItem {
  label: string
  to: string
  permission: string
  /** Task that delivers the real page; placeholder until then. */
  task: string
}

export const NAV_ITEMS: NavItem[] = [
  { label: 'Dashboard', to: '/dashboard', permission: 'analytics.read', task: 'T9' },
  { label: 'Campaigns', to: '/campaigns', permission: 'analytics.read', task: 'T9' },
  { label: 'Alerts', to: '/alerts', permission: 'anomalies.read', task: 'T11' },
  { label: 'Reports', to: '/reports', permission: 'reports.read', task: 'T14' },
  { label: 'Budget simulator', to: '/simulator', permission: 'simulations.read', task: 'T16' },
  { label: 'Ad accounts', to: '/ad-accounts', permission: 'adaccounts.read', task: 'T9' },
  { label: 'Members', to: '/members', permission: 'invitations.manage', task: 'later' },
  { label: 'Audit log', to: '/audit', permission: 'audit.read', task: 'later' },
]

export function visibleNavItems(permissions: readonly string[]): NavItem[] {
  const granted = new Set(permissions)
  return NAV_ITEMS.filter((item) => granted.has(item.permission))
}
