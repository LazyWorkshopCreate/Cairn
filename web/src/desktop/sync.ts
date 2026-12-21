import { invoke } from '@tauri-apps/api/core'
import { ApiError, type SearchHit } from '../api'
import { isAbortError } from '../shared/searchHighlight'

export interface SyncStatus {
  id: string
  name: string
  syncMode: string
  localState: string
  lastVerifiedAt: string | null
  manifestEtag: string | null
  pendingOps: number
  /** 离线租约内且未被撤销：只有此时本地缓存允许离线读（§7.5）。 */
  offlineAvailable: boolean
}

export interface SyncResult {
  succeeded: number
  conflicts: number
  retried: number
  failed: number
  authRequired: boolean
  accessLost: string[]
  quotaExceeded: boolean
  retryAfterSeconds: number | null
}

/** 重放结束不等于全部写回。剩余操作数取自随后读取的对应知识库状态。 */
export function syncFeedback(result: SyncResult, remaining: number | undefined) {
  if (result.authRequired) return { error: '需要重新连接服务端。' }
  if (result.accessLost?.length) return { error: '知识库访问权限已变化，请检查离线范围。' }
  if (result.failed) return { error: `有 ${result.failed} 项同步失败，请重试。` }
  if (result.conflicts) return { message: '同步发现冲突，请先对比内容再处理。' }
  if (result.quotaExceeded) return { error: '本机缓存空间不足，部分文件只能在线访问。' }
  if (result.retryAfterSeconds) return { message: `同步暂时受限，约 ${Math.ceil(result.retryAfterSeconds / 60)} 分钟后重试。` }
  if (result.retried || remaining) return { message: '部分修改仍在等待同步。' }
  return { message: remaining === undefined ? '同步已结束，请刷新查看队列。' : '已同步。' }
}

export interface LocalSearchHit {
  nodeId: string
  workspaceId: string
  name: string
  snippet: string
}

export async function syncStatuses(): Promise<SyncStatus[]> {
  return invoke<SyncStatus[]>('sync_status')
}

export async function syncNow(workspaceId: string): Promise<SyncResult> {
  return invoke<SyncResult>('sync_now', { workspaceId })
}

export async function setSyncMode(workspaceId: string, mode: 'none' | 'text' | 'full'): Promise<void> {
  await invoke('sync_set_mode', { workspaceId, mode })
}

export async function localSearch(query: string, limit = 50): Promise<LocalSearchHit[]> {
  return invoke<LocalSearchHit[]>('local_search', { query, limit })
}

const MAX_ERROR_CHAIN_DEPTH = 8
const NON_FALLBACK_AUTH_OR_CLIENT_PATTERN = /凭据已失效|需要重新授权|重新授权|本地资料已锁定|离线租约已到期|不允许离线访问|服务器实例已变更|auth_required|unauthorized|forbidden|bad request|access denied|未授权|登录已失效|无权|重新配对|重新登录|\b(400|401|403|404|409|422|429)\b|请求失败[（(]\s*4\d\d\s*[)）]/i
const LOCAL_FALLBACK_ERROR_PATTERN = /网络连接暂不可用|网络|连接|超时|离线|不可达|不可用|failed to fetch|network|offline|timed out|timeout|connect|dns|econn|unreachable|error sending request|请求失败[（(]\s*5\d\d\s*[)）]/i

function collectErrorChain(root: unknown): unknown[] {
  const seen = new Set<unknown>()
  const result: unknown[] = []
  const queue: Array<{ node: unknown; depth: number }> = [{ node: root, depth: 0 }]

  while (queue.length > 0) {
    const { node, depth } = queue.shift()!
    if (node === null || node === undefined || depth > MAX_ERROR_CHAIN_DEPTH) continue
    if (typeof node === 'object') {
      if (seen.has(node)) continue
      seen.add(node)
    }
    result.push(node)
    if (typeof node === 'object') {
      const record = node as Record<string, unknown>
      if ('cause' in record && record.cause !== undefined) {
        queue.push({ node: record.cause, depth: depth + 1 })
      }
      if ('error' in record && record.error !== undefined) {
        queue.push({ node: record.error, depth: depth + 1 })
      }
      if ('response' in record && record.response !== undefined) {
        queue.push({ node: record.response, depth: depth + 1 })
      }
    }
  }
  return result
}

const NUMERIC_STATUS_PATTERN = /^\s*\d{1,3}\s*$/

function parseStatusValue(raw: unknown): number | null {
  if (typeof raw === 'number' && Number.isFinite(raw)) return raw
  if (typeof raw === 'string' && NUMERIC_STATUS_PATTERN.test(raw)) return Number(raw.trim())
  return null
}

function readNodeStatus(node: unknown): number | null {
  if (node instanceof ApiError && Number.isFinite(node.status)) return node.status
  if (typeof node === 'object' && node !== null) {
    const record = node as Record<string, unknown>
    const status = parseStatusValue(record.status)
    if (status !== null) return status
    const statusCode = parseStatusValue(record.statusCode)
    if (statusCode !== null) return statusCode
  }
  return null
}

function readNodeTexts(node: unknown): string[] {
  if (typeof node === 'string') return node.trim() ? [node] : []
  if (typeof node !== 'object' || node === null) return []
  const texts: string[] = []
  const record = node as Record<string, unknown>
  if (typeof record.message === 'string' && record.message.trim()) texts.push(record.message)
  if (typeof record.code === 'string' && record.code.trim()) texts.push(record.code)
  return texts
}

/**
 * 判断服务端 `/v1/search` 失败是否允许回退到本地 SQLCipher FTS5 索引。
 * Pass 1 递归硬拒绝任意层级的 AbortError、HTTP 1xx–4xx 或鉴权/租约/客户端错误；
 * Pass 2 仅对显式 HTTP 5xx / status 0 或网络/离线/超时错误放行；未知/空错误一律返回 false。
 */
export function isLocalSearchFallbackError(cause: unknown, _offlineHint = false): boolean {
  const chain = collectErrorChain(cause)

  // Pass 1: Hard-deny any auth, client, lease, or abort error anywhere in the chain.
  for (const node of chain) {
    if (isAbortError(node)) return false
    const status = readNodeStatus(node)
    if (status !== null && status >= 100 && status < 500) return false
    for (const text of readNodeTexts(node)) {
      if (NON_FALLBACK_AUTH_OR_CLIENT_PATTERN.test(text)) return false
    }
  }

  // Pass 2: Allow-list only explicit 5xx / status 0 / network-offline-timeout failures (including .code).
  for (const node of chain) {
    const status = readNodeStatus(node)
    if (status !== null && (status === 0 || (status >= 500 && status <= 599))) {
      return true
    }
    for (const text of readNodeTexts(node)) {
      if (LOCAL_FALLBACK_ERROR_PATTERN.test(text)) return true
    }
  }

  return false
}

export function supportsLocalSearchType(activeType: string): boolean {
  return !activeType || activeType === 'document' || activeType === 'markdown' || activeType === 'html'
}

export function inferLocalDocumentType(name: string): 'markdown' | 'html' {
  const lower = name.trim().toLowerCase()
  return lower.endsWith('.html') || lower.endsWith('.htm') ? 'html' : 'markdown'
}

export function matchesLocalSearchTypeFilter(hitType: 'markdown' | 'html', activeType: string): boolean {
  if (!activeType || activeType === 'document') return true
  return activeType === hitType
}

export function mapLocalSearchHit(hit: LocalSearchHit, query: string): SearchHit {
  const highlightTerms = query
    .trim()
    .split(/\s+/)
    .filter(Boolean)
  return {
    type: inferLocalDocumentType(hit.name),
    workspaceId: hit.workspaceId,
    siteId: null,
    fileNodeId: hit.nodeId,
    path: null,
    name: hit.name,
    description: '',
    humanTags: [],
    generatedTags: [],
    tags: [],
    summary: null,
    securityRiskLevel: 'none',
    snippet: hit.snippet || null,
    highlightTerms,
    pagePath: null,
    headingPath: null,
    status: null,
    projectId: null,
    requirementId: null,
    taskId: null,
    updatedAt: null,
  }
}

export async function setOfflineWorkspaces(ids: string[]): Promise<void> {
  await invoke('sync_set_offline_workspaces', { ids })
}

/** 把未写回的本地草稿导出到用户选择的目录（权限撤销后唯一的取回通道）。 */
export async function exportSyncDrafts(workspaceId: string): Promise<number> {
  return invoke<number>('export_drafts', { workspaceId })
}
