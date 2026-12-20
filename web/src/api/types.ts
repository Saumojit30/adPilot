// Hand-written DTO types mirroring Application DTOs (T8 decision 3;
// revisit OpenAPI codegen at T9 when the surface grows).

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
