import { ApiError, api, raw } from './api'

export interface RevisionItem {
  id: string
  revisionNumber: number
  parentRevisionId: string | null
  restoredFromRevisionId: string | null
  restoredFromRevisionNumber: number | null
  authorUserId: string
  authorDisplayName: string
  sourceKind: string
  sourceClientId: string | null
  note: string | null
  contentType: string
  length: number
  sha256: string
  createdAt: string
  isCurrent: boolean
}

export interface RevisionListResponse {
  nodeId: string
  name: string
  kind: number
  currentRevisionId: string
  currentRevisionNumber: number
  totalCount: number
  hasMore: boolean
  nextBeforeRevisionNumber: number | null
  items: RevisionItem[]
}

export interface RestoreRevisionResponse {
  restored: boolean
  alreadyCurrent: boolean
  nodeId: string
  revisionId: string
  revisionNumber: number
  restoredFromRevisionId?: string
  restoredFromRevisionNumber?: number
}

export interface DuplicateRevisionResponse {
  id: string
  parentId: string | null
  name: string
  kind: number
  revisionId: string
  revisionNumber: number
  restoredFromRevisionId: string
  restoredFromRevisionNumber: number
}

export interface CompareRevisionSummary {
  id: string
  revisionNumber: number
  length: number
  sha256: string
  contentType: string
  createdAt: string
  authorDisplayName: string
}

export interface CompareSummary {
  addedLines: number
  removedLines: number
  hunkCount: number
  deltaBytes: number
  patchTruncated: boolean
}

export interface BlockDiff {
  changeType: 'added' | 'removed' | 'modified'
  baseBlockKey: string | null
  targetBlockKey: string | null
  label: string
}

export type CompareMode =
  | 'identical'
  | 'text_diff'
  | 'image_visual'
  | 'pdf_visual'
  | 'binary_meta'
  | 'too_large'
  | 'timeout'

export interface CompareResponse {
  nodeId: string
  kind: number
  compareMode: CompareMode
  identical: boolean
  base: CompareRevisionSummary
  target: CompareRevisionSummary
  summary: CompareSummary
  unifiedDiff: string | null
  blockDiffs: BlockDiff[]
  exceededReason?: string | null
  viewerSupported?: boolean | null
}

export interface RevisionTimelineGroup {
  primary: RevisionItem
  collapsed: RevisionItem[]
}

export class RevisionActionError extends ApiError {
  constructor(
    status: number,
    public code: string,
    message: string,
    public currentRevisionId?: string,
  ) {
    super(status, message)
  }
}

const TEN_MINUTES_MS = 10 * 60 * 1000
const COLLAPSIBLE_SOURCES = new Set(['web', 'desktop', 'cli', 'unknown'])
const PLAIN_TEXT_ATTACHMENT_EXTS = new Set([
  '.txt', '.csv', '.tsv', '.json', '.xml', '.yaml', '.yml', '.log', '.sql', '.tex',
])

export function isPlainTextAttachment(name: string | null | undefined): boolean {
  if (!name) return false
  const dot = name.lastIndexOf('.')
  if (dot < 0) return false
  return PLAIN_TEXT_ATTACHMENT_EXTS.has(name.slice(dot).toLowerCase())
}

export async function listRevisions(
  workspaceId: string,
  nodeId: string,
  options: { limit?: number; beforeRevisionNumber?: number | null } = {},
): Promise<RevisionListResponse> {
  const params = new URLSearchParams()
  params.set('limit', String(options.limit ?? 30))
  if (options.beforeRevisionNumber && options.beforeRevisionNumber > 0) {
    params.set('beforeRevisionNumber', String(options.beforeRevisionNumber))
  }
  return api<RevisionListResponse>(
    `/v1/workspaces/${encodeURIComponent(workspaceId)}/files/nodes/${encodeURIComponent(nodeId)}/revisions?${params}`,
  )
}

export async function compareRevisions(
  workspaceId: string,
  nodeId: string,
  baseRevisionId: string,
  targetRevisionId?: string | null,
  options: { mode?: 'full' | 'summary' | 'patch' | 'blocks'; contextLines?: number } = {},
): Promise<CompareResponse> {
  const params = new URLSearchParams({ baseRevisionId })
  if (targetRevisionId) params.set('targetRevisionId', targetRevisionId)
  if (options.mode) params.set('mode', options.mode)
  if (options.contextLines !== undefined) params.set('contextLines', String(options.contextLines))

  const response = await raw(
    `/v1/workspaces/${encodeURIComponent(workspaceId)}/files/nodes/${encodeURIComponent(nodeId)}/compare?${params}`,
  )
  if (!response.ok) {
    if (response.status === 429) {
      throw new RevisionActionError(429, 'rate_limited', '对比请求过于频繁，请稍后再试。')
    }
    throw new RevisionActionError(response.status, 'compare_failed', `对比失败（${response.status}）`)
  }
  return (await response.json()) as CompareResponse
}

export async function restoreRevision(
  workspaceId: string,
  nodeId: string,
  revisionId: string,
  ifMatchTag: string,
  note?: string | null,
): Promise<RestoreRevisionResponse> {
  const response = await raw(
    `/v1/workspaces/${encodeURIComponent(workspaceId)}/files/nodes/${encodeURIComponent(nodeId)}/revisions/${encodeURIComponent(revisionId)}/restore`,
    {
      method: 'POST',
      headers: { 'Content-Type': 'application/json', 'If-Match': ifMatchTag },
      body: JSON.stringify(note && note.trim() ? { note: note.trim() } : {}),
    },
  )
  if (!response.ok) {
    const payload = await safeErrorJson(response)
    if (response.status === 412) {
      throw new RevisionActionError(
        412,
        payload.error ?? 'revision_conflict',
        '文档在别处已更新到新版本，请刷新历史列表后重新确认恢复。',
        payload.currentRevisionId,
      )
    }
    if (response.status === 422 && payload.error === 'note_too_long') {
      throw new RevisionActionError(422, 'note_too_long', '恢复说明不能超过 200 个字符。')
    }
    throw new RevisionActionError(
      response.status,
      payload.error ?? 'restore_failed',
      `恢复失败（${response.status}）`,
    )
  }
  return (await response.json()) as RestoreRevisionResponse
}

export async function duplicateRevision(
  workspaceId: string,
  nodeId: string,
  revisionId: string,
  options: { name?: string; parentId?: string; note?: string } = {},
): Promise<DuplicateRevisionResponse> {
  const body: Record<string, unknown> = {}
  if (options.name?.trim()) body.name = options.name.trim()
  if (options.parentId) body.parentId = options.parentId
  if (options.note?.trim()) body.note = options.note.trim()

  const response = await raw(
    `/v1/workspaces/${encodeURIComponent(workspaceId)}/files/nodes/${encodeURIComponent(nodeId)}/revisions/${encodeURIComponent(revisionId)}/duplicate`,
    {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(body),
    },
  )
  if (!response.ok) {
    const payload = await safeErrorJson(response)
    const errorMap: Record<string, string> = {
      extension_conflict: '副本扩展名必须与原文件保持一致，不能更改文件类型。',
      path_conflict: '目标文件夹中已存在同名文件，请修改名称。',
      invalid_name: '文件名包含不支持的字符或长度超限。',
      note_too_long: '备注不能超过 200 个字符。',
    }
    throw new RevisionActionError(
      response.status,
      payload.error ?? 'duplicate_failed',
      errorMap[payload.error ?? ''] ?? `另存为副本失败（${response.status}）`,
    )
  }
  return (await response.json()) as DuplicateRevisionResponse
}

export async function readRevisionText(workspaceId: string, revisionId: string): Promise<string> {
  const response = await raw(
    `/v1/workspaces/${encodeURIComponent(workspaceId)}/revisions/${encodeURIComponent(revisionId)}/content`,
  )
  if (!response.ok) {
    throw new RevisionActionError(response.status, 'read_failed', `读取历史版本失败（${response.status}）`)
  }
  return response.text()
}

export async function readRevisionBlobUrl(workspaceId: string, revisionId: string): Promise<string> {
  const response = await raw(
    `/v1/workspaces/${encodeURIComponent(workspaceId)}/revisions/${encodeURIComponent(revisionId)}/content`,
  )
  if (!response.ok) {
    throw new RevisionActionError(response.status, 'read_failed', `读取版本文件失败（${response.status}）`)
  }
  return URL.createObjectURL(await response.blob())
}

export function revisionContentUrl(workspaceId: string, revisionId: string, download = false): string {
  const base = `/v1/workspaces/${encodeURIComponent(workspaceId)}/revisions/${encodeURIComponent(revisionId)}/content`
  return download ? `${base}?download=1` : base
}

export function historicalPreviewUrl(
  workspaceId: string,
  nodeId: string,
  revisionId: string,
  theme: 'light' | 'dark' = 'light',
  wide = false,
): string {
  const params = new URLSearchParams({
    revisionId,
    theme,
    wide: String(wide),
  })
  return `/v1/workspaces/${encodeURIComponent(workspaceId)}/files/nodes/${encodeURIComponent(nodeId)}/preview?${params}`
}

export function defaultDuplicateName(fileName: string, revisionNumber: number): string {
  const dot = fileName.lastIndexOf('.')
  if (dot <= 0) return `${fileName} (v${revisionNumber} 副本)`
  const stem = fileName.slice(0, dot)
  const ext = fileName.slice(dot)
  return `${stem} (v${revisionNumber} 副本)${ext}`
}

/**
 * 默认折叠时间轴上同一作者、同一普通保存端在 10 分钟内的连续保存；
 * 当前版本、带有人工备注的版本、以及恢复/副本里程碑节点绝不折进折叠组，保证审计一目了然。
 */
export function collapseRapidRevisions(
  items: RevisionItem[],
  pinnedIds: ReadonlySet<string> = new Set(),
): RevisionTimelineGroup[] {
  const groups: RevisionTimelineGroup[] = []
  let activeGroup: RevisionTimelineGroup | null = null

  for (const item of items) {
    const itemTime = Date.parse(item.createdAt)
    const canBeCollapsedIntoPrevious = Boolean(
      activeGroup
      && !item.isCurrent
      && !activeGroup.primary.isCurrent
      && !pinnedIds.has(item.id)
      && !item.note
      && !activeGroup.primary.note
      && COLLAPSIBLE_SOURCES.has(item.sourceKind)
      && COLLAPSIBLE_SOURCES.has(activeGroup.primary.sourceKind)
      && item.authorUserId === activeGroup.primary.authorUserId
      && item.sourceKind === activeGroup.primary.sourceKind
      && Number.isFinite(itemTime)
      && Number.isFinite(Date.parse(activeGroup.primary.createdAt))
      && Math.abs(Date.parse(activeGroup.primary.createdAt) - itemTime) <= TEN_MINUTES_MS,
    )

    if (canBeCollapsedIntoPrevious && activeGroup) {
      activeGroup.collapsed.push(item)
      continue
    }

    activeGroup = { primary: item, collapsed: [] }
    groups.push(activeGroup)
  }

  return groups
}

export function formatSourceKind(sourceKind: string): string {
  return (
    {
      web: 'Web',
      desktop: '桌面端',
      cli: 'CLI',
      restore: '恢复',
      duplicate: '副本',
      unknown: '同步',
    } as Record<string, string>
  )[sourceKind] ?? sourceKind
}

export function formatBytes(bytes: number): string {
  const abs = Math.abs(bytes)
  const sign = bytes < 0 ? '-' : ''
  if (abs < 1024) return `${sign}${abs} B`
  if (abs < 1024 * 1024) return `${sign}${(abs / 1024).toFixed(1)} KiB`
  return `${sign}${(abs / (1024 * 1024)).toFixed(2)} MiB`
}

export function formatDeltaBytes(delta: number): string {
  if (delta === 0) return '0 B'
  return `${delta > 0 ? '+' : ''}${formatBytes(delta)}`
}

export function formatTimestamp(iso: string): string {
  const date = new Date(iso)
  if (Number.isNaN(date.getTime())) return iso
  return date.toLocaleString('zh-CN', {
    month: '2-digit',
    day: '2-digit',
    hour: '2-digit',
    minute: '2-digit',
  })
}

async function safeErrorJson(
  response: Response,
): Promise<{ error?: string; currentRevisionId?: string }> {
  try {
    return (await response.json()) as { error?: string; currentRevisionId?: string }
  } catch {
    return {}
  }
}
