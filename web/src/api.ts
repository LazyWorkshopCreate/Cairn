import { isDesktopShell } from './platform'
import { desktopRaw } from './desktop/bridge'
import { projectUuidPattern } from './taskRoutes'

export interface Me {
  id: string
  displayName: string
  defaultWorkspaceId: string
}
export interface BrowserAuthProvider {
  slug: string
  kind: 'google' | 'github' | 'oidc' | string
  displayName: string
  loginUrl: string
}
export interface BrowserAuthConfig {
  paired: boolean
  loopbackBootstrap: boolean
  autoLoopbackBootstrap?: boolean
  refreshAvailable: boolean
  oidcEnabled: boolean
  oidcLoginUrl: string | null
  externalAuthEnabled?: boolean
  externalAuthConfigured?: boolean
  deviceBrowserLoginEnabled?: boolean
  providers?: BrowserAuthProvider[]
  canonicalOrigin: string
  demoStudioEnabled?: boolean
}
export interface OwnerExternalIdentityDto {
  id: string
  providerId?: string | null
  originKind: 'host_managed' | 'database' | string
  providerKind: 'google' | 'github' | 'oidc' | string
  issuer: string
  subject: string
  externalEmail?: string | null
  externalLogin?: string | null
  displayName?: string | null
  boundAt: string
  lastLoginAt?: string | null
}
export interface ExternalAuthProviderDto {
  id: string | null
  slug: string
  kind: 'google' | 'github' | 'oidc'
  gitHubAppType?: 'classic_oauth_app' | 'github_app' | null
  displayName: string
  enabled: boolean
  hostManaged: boolean
  authority: string
  normalizedIssuer: string
  clientId: string
  hasSecret: boolean
  secretNeedsReentry: boolean
  scopes: string
  allowedOwnerSubject?: string | null
  allowedOwnerEmail?: string | null
  allowedGoogleHostedDomain?: string | null
  googleSelectAccount: boolean
  gitHubSelectAccount: boolean
  displayOrder: number
  version: number
  readyToEnable: boolean
  isBound: boolean
  callbackUri: string
  binding?: OwnerExternalIdentityDto | null
  createdAt?: string | null
  updatedAt?: string | null
}
export interface ExternalAuthSettingsResponse {
  hostManagedPolicy: boolean
  allowLocalLoopbackWithoutLogin: boolean
  loopbackRequirePairing: boolean
  canonicalOrigin: string
  publicOriginIsHttps: boolean
  outboundProxyConfigured: boolean
  proxyAllowCustomOidc: boolean
  allowPrivateOidcHosts: boolean
  disableDbExternalAuth: boolean
  externalAuthConfigured: boolean
  providers: ExternalAuthProviderDto[]
  bindings: OwnerExternalIdentityDto[]
}
export interface ExternalAuthCheckDto {
  name: string
  ok: boolean
  detail: string
}
export interface ExternalAuthTestResult {
  ok: boolean
  kind: string
  checks: ExternalAuthCheckDto[]
  warnings: string[]
  durationMs: number
}
export interface Workspace {
  id: string
  ownerUserId: string
  name: string
  description: string
  tags: string[]
  metadataVersion: number
}
export interface FileNode {
  id: string; name: string; kind: number; description: string; tags: string[]
  treeVersion: number; currentRevisionId: string | null; path: string; parentId?: string
  isLeaf: boolean; previewOnly?: boolean
}
export interface SecurityFinding {
  source: string
  category: string
  ruleId?: string | null
  reason: string
  evidence?: string | null
}
export interface SecurityScanInfo {
  scanned: boolean
  riskLevel: 'none' | 'high' | string
  categories: string[]
  findings: SecurityFinding[]
  scannedAt: string | null
}
export function isHighRiskTag(tag: string): boolean {
  const t = tag.trim()
  return t === '高危内容' || t.startsWith('高危:') || t.startsWith('高危：')
}
export function securityCategoryLabel(category: string): string {
  if (category === 'malicious_instruction') return '恶意指令'
  if (category === 'malicious_script') return '恶意脚本'
  return category
}
export function securitySourceLabel(source: string): string {
  if (source === 'both') return '规则+模型'
  if (source === 'rule') return '规则引擎'
  if (source === 'llm') return '模型研判'
  return source
}
export interface SearchHit {
  type: string
  workspaceId: string | null
  siteId: string | null
  fileNodeId: string | null
  path: string | null
  name: string
  description?: string
  humanTags?: string[]
  generatedTags?: string[]
  tags?: string[]
  summary?: string | null
  securityRiskLevel?: string
  score?: number
  snippet?: string | null
  highlightTerms?: string[]
  pagePath?: string | null
  headingPath?: string | null
  status?: string | null
  projectId?: string | null
  requirementId?: string | null
  taskId?: string | null
  updatedAt?: string | null
}

export interface SearchQueryParams {
  q?: string
  tag?: string
  type?: string
  cursor?: string | null
  limit?: number
  includeSnippets?: boolean
  workspaceId?: string
}

export interface SearchResponse {
  results: SearchHit[]
  totalReturned?: number
  nextCursor: string | null
  hasMore: boolean
}

export function buildSearchQuery(params: SearchQueryParams): URLSearchParams {
  const qs = new URLSearchParams()
  if (params.q?.trim()) qs.set('q', params.q.trim())
  if (params.tag?.trim()) qs.set('tag', params.tag.trim())
  if (params.type?.trim()) qs.set('type', params.type.trim())
  if (params.workspaceId?.trim()) qs.set('workspaceId', params.workspaceId.trim())
  if (params.limit !== undefined) qs.set('limit', String(params.limit))
  if (params.includeSnippets !== undefined) qs.set('includeSnippets', String(params.includeSnippets))
  if (params.cursor?.trim()) qs.set('cursor', params.cursor.trim())
  return qs
}

export function searchResources(params: SearchQueryParams, init?: ApiRequestInit): Promise<SearchResponse> {
  const qs = buildSearchQuery(params)
  return api<SearchResponse>(`/v1/search?${qs.toString()}`, init)
}

export class ApiError extends Error {
  constructor(
    public status: number,
    message: string,
    public error?: string,
    public field?: string,
    public details?: Record<string, unknown>,
    public canonicalOrigin?: string,
    public currentVersion?: number,
  ) { super(message) }

  static async from(response: Response) {
    const fallback = new ApiError(response.status, `请求失败（${response.status}）`)
    if (!response.headers.get('content-type')?.includes('json')) return fallback
    try {
      const body = await response.json()
      if (!body || typeof body !== 'object') return fallback
      return new ApiError(
        response.status,
        typeof body.message === 'string' ? body.message.slice(0, 500) : fallback.message,
        typeof body.error === 'string' ? body.error : undefined,
        typeof body.field === 'string' ? body.field : undefined,
        body.details && typeof body.details === 'object' && !Array.isArray(body.details) ? body.details : undefined,
        typeof body.canonicalOrigin === 'string' ? body.canonicalOrigin : undefined,
        typeof body.currentVersion === 'number' ? body.currentVersion : undefined,
      )
    } catch { return fallback }
  }
}

export type ApiRequestInit = RequestInit & { networkOnly?: boolean; isCurrentSession?: () => boolean }

export type RefreshOutcome = 'refreshed' | 'unauthorized' | 'unavailable'

type SessionBoundary = {
  controller: AbortController
  refresh?: Promise<RefreshOutcome>
  csrf?: string
  csrfPreflight?: Promise<void>
}
let sessionBoundary: SessionBoundary = { controller: new AbortController() }
const sessionExpiredListeners = new Set<() => void>()

export function onSessionExpired(listener: () => void): () => void {
  sessionExpiredListeners.add(listener)
  return () => { sessionExpiredListeners.delete(listener) }
}

export function advanceWebAuthBoundary() {
  sessionBoundary.controller.abort()
  sessionBoundary = { controller: new AbortController() }
}

function notifySessionExpired(): void {
  sessionExpiredListeners.forEach(listener => { listener() })
}

function isMutatingMethod(method?: string): boolean {
  return Boolean(method && !['GET', 'HEAD'].includes(method.toUpperCase()))
}

function isReplayableBody(body: RequestInit['body']): boolean {
  return typeof ReadableStream === 'undefined' || !(body instanceof ReadableStream)
}

function shouldAttemptRefresh(path: string, init?: RequestInit): boolean {
  if (!isReplayableBody(init?.body)) return false
  const normalized = path.split('?')[0] ?? path
  return !/^\/v1\/auth\/(refresh|bootstrap|logout|config|csrf|oidc\/|pairing-codes\/redeem-web)/.test(normalized)
}

async function fetchCsrfToken(): Promise<string> {
  const boundary = sessionBoundary
  const signal = boundary.controller.signal
  const csrf = await fetch('/v1/auth/csrf', { credentials: 'same-origin', cache: 'no-store', signal })
  if (!csrf.ok) throw new ApiError(csrf.status, '无法取得安全令牌')
  const { csrfToken } = await csrf.json() as { csrfToken: string }
  signal.throwIfAborted()
  boundary.csrf = csrfToken
  return csrfToken
}

export function prepareBrowserDraftWrite(): Promise<void> {
  if (isDesktopShell()) return Promise.resolve()
  const boundary = sessionBoundary
  boundary.csrfPreflight ??= fetchCsrfToken().then(() => {}).finally(() => { boundary.csrfPreflight = undefined })
  return boundary.csrfPreflight
}

export async function performBrowserFetch(path: string, init?: RequestInit): Promise<Response> {
  const headers = new Headers(init?.headers)
  if (isMutatingMethod(init?.method)) {
    headers.set('X-CSRF-TOKEN', init?.keepalive && sessionBoundary.csrf ? sessionBoundary.csrf : await fetchCsrfToken())
  }
  init?.signal?.throwIfAborted()
  return fetch(path, { ...init, headers, credentials: 'same-origin', cache: 'no-store' })
}

/**
 * 单飞刷新浏览器会话（利用 90 天刷新密钥 Cookie 续签 6 小时会话 Cookie）。
 * 刷新期间与重放请求均重新获取 CSRF 令牌，避免匿名态与登录态切换后 CSRF 校验失败；
 * 仅在服务端明确拒绝刷新（400/401/403）时通知会话失效，503 或网络波动不误踢出登录态。
 */
export async function refreshWebSession(isCurrentSession?: () => boolean): Promise<RefreshOutcome> {
  if (isDesktopShell() || isCurrentSession?.() === false) return 'unavailable'
  const boundary = sessionBoundary
  const signal = boundary.controller.signal
  const request = boundary.refresh ??= (async (): Promise<RefreshOutcome> => {
    try {
      const response = await performBrowserFetch('/v1/auth/refresh', { method: 'POST', signal })
      if (response.ok) return 'refreshed'
      if (response.status === 400 || response.status === 401 || response.status === 403) return 'unauthorized'
      return 'unavailable'
    } catch {
      return 'unavailable'
    } finally {
      boundary.refresh = undefined
    }
  })()
  const outcome = await request
  if (signal.aborted) return 'unavailable'
  if (outcome === 'unauthorized' && isCurrentSession?.() !== false && request !== lastExpiredRefresh) {
    lastExpiredRefresh = request
    notifySessionExpired()
  }
  return outcome
}

let lastExpiredRefresh: Promise<RefreshOutcome> | undefined

export async function api<T>(path: string, init?: ApiRequestInit): Promise<T> {
  const response = await raw(path, init)
  if (!response.ok) throw await ApiError.from(response)
  if (response.status === 204) return undefined as T
  return response.json() as Promise<T>
}

export async function raw(path: string, options?: ApiRequestInit): Promise<Response> {
  return request(path, options)
}

const analyticsReadPath = new RegExp(`^/v1/projects/(?:all|${projectUuidPattern})/analytics/reports/(?:preview|drilldown)$`)

export async function postAnalyticsReadonly<T>(path: string, body: unknown): Promise<T> {
  if (!analyticsReadPath.test(path)) throw new Error('无效的统计查询路径。')
  const response = await request(path, { method: 'POST', networkOnly: true,
    headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) })
  if (!response.ok) throw await ApiError.from(response)
  return response.json() as Promise<T>
}

async function request(path: string, options?: ApiRequestInit): Promise<Response> {
  const { isCurrentSession, ...transportOptions } = options ?? {}
  const boundary = sessionBoundary
  const isCurrent = () => boundary === sessionBoundary && isCurrentSession?.() !== false
  if (isDesktopShell()) {
    const desktopResponse = await desktopRaw(path, transportOptions)
    return desktopResponse
  }
  const { networkOnly: _networkOnly, ...init } = transportOptions
  const response = await performBrowserFetch(path, init)
  if (!isCurrent()) return response
  if (response.status !== 401 || !shouldAttemptRefresh(path, init)) {
    return response
  }
  const outcome = await refreshWebSession(isCurrent)
  if (outcome !== 'refreshed' || !isCurrent()) {
    return response
  }
  const retried = await performBrowserFetch(path, init)
  return retried
}

export const fileUrl = (workspaceId: string, path: string) =>
  `/v1/workspaces/${workspaceId}/files/${path.split('/').map(encodeURIComponent).join('/')}`
export const fileContentUrl = (workspaceId: string, nodeId: string) =>
  `/v1/workspaces/${encodeURIComponent(workspaceId)}/files/nodes/${encodeURIComponent(nodeId)}/content`
export const previewUrl = (workspaceId: string, path: string) =>
  `/v1/workspaces/${workspaceId}/previews/${path.split('/').map(encodeURIComponent).join('/')}`
