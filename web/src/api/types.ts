// Hand-written DTO types mirroring Application DTOs (T8 decision 3;
// T9 revisited codegen and kept hand-written — shapes are pinned in
// api-contract and the analytics surface is stable).

/** Money as decimal string, never a float (api-contract, T7). */
export type DecimalString = string & { readonly __brand: 'DecimalString' }

export interface UserDto {
  id: string
  email: string
  displayName: string
}

export interface MembershipDto {
  organizationId: string
  name: string
  role: string
}

export interface ActiveOrganizationDto {
  id: string
  name: string
  role: string
}

export interface AuthResponse {
  accessToken: string
  refreshToken: string
  expiresInSeconds: number
  user: UserDto
  activeOrganization: ActiveOrganizationDto | null
  memberships: MembershipDto[]
  /** Server role->permission map for the active org (T8 decision 6). */
  permissions: string[]
}

export interface MeResponse {
  user: UserDto
  activeOrganization: ActiveOrganizationDto | null
  memberships: MembershipDto[]
  permissions: string[]
}

export interface CreateOrganizationResponse extends AuthResponse {
  organization: {
    id: string
    name: string
    reportingCurrency: string
    sensitivity: string
  }
}

// --- Analytics (T7 endpoints, T9 dashboard) -------------------------
// Money/ratio fields are decimal strings; impressions/clicks are
// integers; undefined ratios are null, never a fake 0 (T7 semantics).

export interface DateRangeDto {
  from: string
  to: string
}

/** Overview metric: value/previous decimal-string (or integer count). */
export interface MetricChangeDto {
  value: DecimalString | number | null
  previous: DecimalString | number | null
  changePct: number | null
}

export interface OverviewTotalsDto {
  spend: MetricChangeDto
  impressions: MetricChangeDto
  clicks: MetricChangeDto
  conversions: MetricChangeDto
  revenue: MetricChangeDto
  ctrPct: MetricChangeDto
  cpc: MetricChangeDto
  cpm: MetricChangeDto
  cvrPct: MetricChangeDto
  cpa: MetricChangeDto
  roas: MetricChangeDto
}

export interface ChannelTotalsDto {
  channel: string
  spend: DecimalString
  impressions: number
  clicks: number
  conversions: DecimalString
  revenue: DecimalString
  ctrPct: DecimalString | null
  cpc: DecimalString | null
  cpm: DecimalString | null
  cvrPct: DecimalString | null
  cpa: DecimalString | null
  roas: DecimalString | null
}

export interface OverviewDto {
  range: DateRangeDto
  previousRange: DateRangeDto
  currency: string
  asOfUtc: string
  totals: OverviewTotalsDto
  byChannel: ChannelTotalsDto[]
  lastSyncUtc: string | null
  isStale: boolean
}

export interface TrendPointDto {
  date: string
  value: DecimalString | number | null
  hasData: boolean
}

export interface TrendSeriesDto {
  channel: string
  points: TrendPointDto[]
}

export interface TrendDto {
  range: DateRangeDto
  metric: string
  groupBy: string
  currency: string
  points: TrendPointDto[] | null
  series: TrendSeriesDto[] | null
}

export interface ChannelsDto {
  range: DateRangeDto
  currency: string
  items: ChannelTotalsDto[]
}

export interface CampaignRowDto {
  id: string
  name: string
  channel: string
  status: string
  adAccountId: string
  adAccountName: string
  spend: DecimalString
  impressions: number
  clicks: number
  conversions: DecimalString
  revenue: DecimalString
  ctrPct: DecimalString | null
  cpc: DecimalString | null
  cpm: DecimalString | null
  cvrPct: DecimalString | null
  cpa: DecimalString | null
  roas: DecimalString | null
}

export interface CampaignsDto {
  range: DateRangeDto
  currency: string
  items: CampaignRowDto[]
  page: number
  pageSize: number
  total: number
}

export interface CampaignDayDto {
  date: string
  hasData: boolean
  spend: DecimalString
  impressions: number
  clicks: number
  conversions: DecimalString
  revenue: DecimalString
  ctrPct: DecimalString | null
  cpc: DecimalString | null
  cpm: DecimalString | null
  cvrPct: DecimalString | null
  cpa: DecimalString | null
  roas: DecimalString | null
}

export interface CampaignDailyDto {
  campaign: {
    id: string
    name: string
    channel: string
    status: string
    adAccountId: string
    adAccountName: string
  }
  range: DateRangeDto
  currency: string
  days: CampaignDayDto[]
}

// --- Ad accounts + sync (T5/T6, T9 minimal page) --------------------

export interface AdAccountDto {
  id: string
  channel: string
  externalAccountId: string
  displayName: string
  currency: string
  status: string
  lastSyncUtc: string | null
  lastError: string | null
}

export interface ConnectAdAccountRequest {
  channel: string
  externalAccountId: string
  credential: string
  displayName?: string
}

export interface SyncRunDto {
  id: string
  adAccountId: string
  fromDate: string
  toDate: string
  status: string
  startedUtc: string
  finishedUtc: string | null
  rowsUpserted: number
  error: string | null
}

// --- Anomaly alerts (T10 API, T11 screen) ---------------------------
// Observed/expected/score are decimal strings (4dp from the API);
// metric/channel are lowercase strings; status/severity are enum
// names. Unknown values must render, not crash (forward-compatible).

export type AnomalyStatus = 'Open' | 'Acknowledged' | 'Snoozed' | 'Dismissed'
export type AnomalySeverity = 'Low' | 'Medium' | 'High'
export type AnomalyMetric = 'spend' | 'ctr' | 'conversions'

export interface AnomalyDto {
  id: string
  campaignId: string
  campaignName: string
  channel: string
  metric: AnomalyMetric | string
  metricDate: string
  observed: DecimalString
  expected: DecimalString
  score: DecimalString
  severity: AnomalySeverity | string
  status: AnomalyStatus | string
  explanation: string
  snoozedUntilUtc: string | null
  resolvedBy: string | null
  resolvedUtc: string | null
}

export interface PagedResponse<T> {
  items: T[]
  page: number
  pageSize: number
  total: number
}

export interface OrganizationDto {
  id: string
  name: string
  reportingCurrency: string
  sensitivity: string
}

// --- Reports (T14 endpoints) ---------------------------------------
// Content/citations are verbatim post-validator text; figures are
// never reformatted client-side (design §7).

export type ReportStatus = 'Queued' | 'Running' | 'Completed' | 'Failed'

export interface QueuedReportResponse {
  id: string
  status: ReportStatus | string
}

export interface ReportCitationDto {
  toolCallId: string
  toolName: string
}

export interface ReportListItemDto {
  id: string
  status: ReportStatus | string
  prompt: string
  from: string
  to: string
  requestedBy: string
  requestedByName: string
  createdUtc: string
  completedUtc: string | null
}

export interface ReportDetailDto extends ReportListItemDto {
  contentMarkdown: string | null
  citations: ReportCitationDto[]
  modelName: string | null
  promptVersion: string | null
  failureReason: string | null
  violations: unknown[]
}

export interface ReportToolCallDto {
  toolCallId: string
  toolName: string
  arguments: Record<string, unknown>
  rowCount: number
  latencyMs: number
  outcome: string
}
