import { randomUuid } from '../shared/uuid'
import { api, ApiError, onSessionExpired } from '../api'
import { isDesktopShell } from '../platform'
import { sessionStatus } from '../desktop/session'

export const statusNames: Record<string, string> = { todo: '待办', in_progress: '进行中', done: '已完成', canceled: '已取消' }
export type Status = string

export interface AllowedTransition {
  to: string
  name: string
  category: string
  color: string
  requireNote: boolean
  label?: string | null
}

export function statusLabel(status: string, statusName?: string | null): string {
  return statusName || statusNames[status] || status
}

export function statusColorClass(status: string, statusColor?: string | null, statusCategory?: string | null): string {
  if (statusColor && ['gray', 'blue', 'amber', 'purple', 'green', 'red'].includes(statusColor)) {
    return 'status-color-' + statusColor
  }
  const cat = statusCategory || status
  if (cat === 'in_progress') return 'status-color-blue'
  if (cat === 'done') return 'status-color-green'
  return 'status-color-gray'
}
const channelNames: Record<string, string> = {
  web: '网页', desktop: '桌面端', mcp: 'MCP Agent', cli: 'CLI', agent: 'Agent',
}
export const channelName = (channel?: string | null) => channel ? channelNames[channel] ?? channel : '—'
export type Mode = 'create' | 'edit' | 'progress' | 'transition' | 'references'
export type RichTextFormat = 'markdown' | 'html'
export type AttachmentPreviewKind = 'image' | 'html_sandbox' | 'text' | 'media' | 'none'
export type TaskPageSize = 10 | 20 | 50
export type TaskColumnKey =
  | 'title'
  | 'latestProgress'
  | 'tags'
  | 'project'
  | 'status'
  | 'assignee'
  | 'workload'
  | 'plannedStartDate'
  | 'dueDate'
  | 'createdAt'
  | 'updatedAt'

export interface TaskColumnPreference {
  key: TaskColumnKey
  visible: boolean
  locked: boolean
}

export interface TaskListPreferences {
  columns: TaskColumnPreference[]
  pageSize: TaskPageSize
  updatedAt: string | null
}

export interface TagSuggestion {
  tag: string
  count: number
}

export interface AttachmentView {
  attachmentId: string
  projectId: string
  fileName: string
  contentType: string
  sizeBytes: number
  sha256: string
  previewable: boolean
  previewKind: AttachmentPreviewKind
  contentPath: string
  previewPath: string | null
  uploadedAt: string
}

export const ALLOWED_TASK_PAGE_SIZES: readonly TaskPageSize[] = [10, 20, 50]

export const DEFAULT_TASK_COLUMNS: readonly TaskColumnPreference[] = [
  { key: 'title', visible: true, locked: true },
  { key: 'latestProgress', visible: true, locked: false },
  { key: 'tags', visible: true, locked: false },
  { key: 'project', visible: true, locked: false },
  { key: 'status', visible: true, locked: false },
  { key: 'assignee', visible: true, locked: false },
  { key: 'workload', visible: true, locked: false },
  { key: 'plannedStartDate', visible: true, locked: false },
  { key: 'dueDate', visible: true, locked: false },
  { key: 'createdAt', visible: false, locked: false },
  { key: 'updatedAt', visible: false, locked: false },
]

export const TASK_COLUMN_LABELS: Record<TaskColumnKey, string> = {
  title: '任务名称',
  latestProgress: '最近进展（副行）',
  tags: '标签',
  project: '所属项目',
  status: '状态',
  assignee: '负责人',
  workload: '工作量',
  plannedStartDate: '计划开始',
  dueDate: '截止日期',
  createdAt: '创建时间',
  updatedAt: '最近更新',
}

export const STORY_POINT_PRESETS: readonly number[] = [0.5, 1, 2, 3, 5, 8, 13]

export function formatPoints(value?: number | null): string {
  if (value == null || !Number.isFinite(value)) return '—'
  const rounded = Math.round(value * 10) / 10
  return Number.isInteger(rounded) ? String(rounded) : rounded.toFixed(1)
}

export function formatWorkloadSummary(estimated?: number | null, spent?: number | null): string {
  const s = spent ?? 0
  if (estimated != null) return `${formatPoints(s)} / ${formatPoints(estimated)} 点`
  if (s > 0) return `${formatPoints(s)} 点`
  return '—'
}

export function parsePointsText(
  raw: string | number | null | undefined,
  options: { allowNegative: boolean; allowZero: boolean; fieldLabel: string },
): { value: number | null; error?: string } {
  const trimmed = raw == null ? '' : String(raw).trim()
  if (!trimmed) return { value: null }
  if (!/^[+-]?\d+(\.\d+)?$/.test(trimmed)) {
    return { value: null, error: `${options.fieldLabel}请输入有效数字（最多 1 位小数）。` }
  }
  const num = Number(trimmed)
  if (!Number.isFinite(num)) {
    return { value: null, error: `${options.fieldLabel}请输入有效数字。` }
  }
  const decimals = trimmed.includes('.') ? trimmed.split('.')[1]!.replace(/0+$/, '').length : 0
  if (decimals > 1) {
    return { value: null, error: `${options.fieldLabel}最多保留 1 位小数。` }
  }
  if (!options.allowNegative && num < 0) {
    return { value: null, error: `${options.fieldLabel}不能为负数。` }
  }
  if (!options.allowZero && num === 0) {
    return { value: null, error: `${options.fieldLabel}不能为 0。` }
  }
  if (num < -10000 || num > 10000) {
    return { value: null, error: `${options.fieldLabel}范围须在 ${options.allowNegative ? '-10000 至 10000' : '0 至 10000'} 之间。` }
  }
  return { value: Math.round(num * 10) / 10 }
}

const columnCatalogMap = new Map<TaskColumnKey, TaskColumnPreference>(
  DEFAULT_TASK_COLUMNS.map(col => [col.key, col]),
)

export function defaultTaskListPreferences(): TaskListPreferences {
  return {
    columns: DEFAULT_TASK_COLUMNS.map(col => ({ ...col })),
    pageSize: 20,
    updatedAt: null,
  }
}

export function normalizeTaskListPreferences(input?: Partial<TaskListPreferences> | null): TaskListPreferences {
  const defaults = defaultTaskListPreferences()
  if (!input || typeof input !== 'object') return defaults
  const pageSize: TaskPageSize = input.pageSize === 10 || input.pageSize === 20 || input.pageSize === 50
    ? input.pageSize
    : 20
  const result: TaskColumnPreference[] = [{ key: 'title', visible: true, locked: true }]
  const seen = new Set<TaskColumnKey>(['title'])
  if (Array.isArray(input.columns)) {
    for (const item of input.columns) {
      if (!item || typeof item !== 'object') continue
      const key = item.key as TaskColumnKey
      const meta = columnCatalogMap.get(key)
      if (!meta || seen.has(key)) continue
      seen.add(key)
      result.push({ key, visible: meta.locked || Boolean(item.visible), locked: meta.locked })
    }
  }
  for (const col of DEFAULT_TASK_COLUMNS) {
    if (!seen.has(col.key)) {
      seen.add(col.key)
      result.push({ ...col })
    }
  }
  return {
    columns: result,
    pageSize,
    updatedAt: typeof input.updatedAt === 'string' ? input.updatedAt : null,
  }
}

export interface Choice { id: string; name: string }
export interface SourceDoc { workspaceId: string; nodeId: string; name: string }
export interface TaskKey { projectId: string; taskId: string }
export interface Row extends TaskKey {
  projectName: string
  requirementId?: string | null
  requirementTitle?: string | null
  title: string
  assigneeId: string | null
  assigneeDisplayName: string
  status: Status
  statusName?: string
  statusCategory?: string
  statusColor?: string
  plannedStartDate: string | null
  dueDate: string | null
  latestProgress: string | null
  version: number
  etag: string
  isOverdue: boolean
  needsReassignment: boolean
  createdAt?: string
  updatedAt: string
  webUrl: string
  tags?: string[]
  attachmentCount?: number
  estimatedPoints?: number | null
  spentPoints?: number
  remainingPoints?: number | null
}
export type InputReference =
  | { kind: 'document'; workspaceId: string; nodeId: string }
  | { kind: 'git'; repositoryUrl: string; commit: string; path?: string; lineStart?: number; lineEnd?: number; permalink?: string }
  | { kind: 'release'; releaseId: string; resultId?: string }
export interface PendingReference { input: InputReference; label: string }
export interface ReferenceView {
  referenceId: string
  kind: 'document' | 'git' | 'release'
  accessible: boolean
  label?: string
  name?: string
  workspaceId?: string
  nodeId?: string
  repositoryUrl?: string
  commit?: string
  path?: string
  permalink?: string
  lineStart?: number
  lineEnd?: number
  projectId?: string
  releaseId?: string
  resultId?: string
  component?: string
  version?: string
  environment?: string
  outcome?: string
  isVoided?: boolean
  webUrl?: string
}
export interface Detail extends Row {
  description: string
  descriptionFormat?: RichTextFormat
  createdAt: string
  createdBy: string
  createdByDisplayName?: string
  closedAt: string | null
  closedBy: string | null
  closedByDisplayName?: string
  closedChannel: string | null
  cancelReason: string | null
  cancelReasonFormat?: RichTextFormat | null
  canWrite: boolean
  allowedTransitions?: AllowedTransition[]
  availableActions?: string[]
  references: ReferenceView[]
  attachments?: AttachmentView[]
}
export interface TaskEvent {
  version: number
  kind: string
  actorId: string
  actorDisplayName?: string
  people?: Record<string, string>
  channel: string
  at: string
  note?: string
  noteFormat?: RichTextFormat
  pointsDelta?: number | null
  eventAttachments?: AttachmentView[]
  changes: {
    fields: Record<string, { from: unknown; to: unknown }>
    addedReferences: ReferenceView[]
    removedReferences: ReferenceView[]
    addedAttachments?: AttachmentView[]
    removedAttachments?: AttachmentView[]
  }
}
export interface Page<T> { items: T[]; nextCursor: string | null }
export interface Bucket extends Page<Row> {
  status: Status
  statusName?: string
  statusCategory?: string
  statusColor?: string
  totalCount: number
}
export type TaskStatusCount = Pick<Bucket, 'status' | 'statusName' | 'statusCategory' | 'statusColor' | 'totalCount'>
export interface GanttAssigneeGroup {
  assigneeId: string | null
  assigneeDisplayName: string
  taskCount: number
  overdueCount: number
  needsReassignmentCount: number
  spanStart: string
  spanEnd: string
  overlapDays: number
  itemsTruncated: boolean
  items: Row[]
  estimatedPoints?: number
  spentPoints?: number
}
export interface Result {
  presentation?: 'list' | 'gantt' | 'status'
  bucketMode?: 'workflow' | 'category'
  businessDate: string
  nextBusinessDayAt: string
  canCreateTask: boolean
  items?: Row[]
  nextCursor?: string | null
  from?: string
  to?: string
  totalCount?: number
  page?: number
  pageSize?: number
  totalPages?: number
  buckets?: Bucket[]
  groupBy?: 'task' | 'assignee'
  assigneeCount?: number
  groups?: GanttAssigneeGroup[]
}

export async function shareableTaskUrl(url: string) {
  if (/^https?:\/\//i.test(url)) return new URL(url).href
  const origin = isDesktopShell() ? (await sessionStatus()).server : window.location.origin
  return new URL(url, origin).href
}

export const taskPath = (scope: string) => '/v1/projects/' + encodeURIComponent(scope) + '/tasks'
export const detailPath = (key: TaskKey) => taskPath(key.projectId) + '/' + encodeURIComponent(key.taskId)
export const taskTagsPath = (scope: string) => taskPath(scope) + '/tags'
export const taskAttachmentsPath = (projectId: string) => taskPath(projectId) + '/attachments'
export const TASK_LIST_PREFS_PATH = '/v1/preferences/tasks-list'
export const readTask = (key: TaskKey) => api<Detail>(detailPath(key))
export const requestOptions: RequestInit & { networkOnly: boolean } = { networkOnly: true }

// Per-account preference cache, strictly isolated by meId and cleared on logout/session expiry.
const taskListPrefsCache = new Map<string, TaskListPreferences>()
onSessionExpired(() => { taskListPrefsCache.clear() })

export function getCachedTaskListPreferences(meId: string): TaskListPreferences | undefined {
  const cached = taskListPrefsCache.get(meId)
  if (!cached) return undefined
  return {
    columns: cached.columns.map(col => ({ ...col })),
    pageSize: cached.pageSize,
    updatedAt: cached.updatedAt,
  }
}

export function setCachedTaskListPreferences(meId: string, prefs: TaskListPreferences): void {
  if (!meId) return
  const normalized = normalizeTaskListPreferences(prefs)
  taskListPrefsCache.set(meId, normalized)
}

export function clearTaskListPreferencesCache(meId?: string): void {
  if (meId) taskListPrefsCache.delete(meId)
  else taskListPrefsCache.clear()
}

export async function readTaskListPreferences(): Promise<TaskListPreferences> {
  const raw = await api<Partial<TaskListPreferences>>(TASK_LIST_PREFS_PATH, requestOptions)
  return normalizeTaskListPreferences(raw)
}

export async function saveTaskListPreferences(
  payload: { columns: { key: TaskColumnKey; visible: boolean }[]; pageSize?: TaskPageSize } | { reset: true },
): Promise<TaskListPreferences> {
  const raw = await api<Partial<TaskListPreferences>>(TASK_LIST_PREFS_PATH, {
    ...requestOptions,
    method: 'PUT',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(payload),
  })
  return normalizeTaskListPreferences(raw)
}

export async function readTaskTags(
  scope: string,
  params?: { q?: string; includeDescendants?: boolean; limit?: number },
): Promise<TagSuggestion[]> {
  const res = await api<{ items?: TagSuggestion[] }>(
    taskTagsPath(scope) + search({
      q: params?.q,
      includeDescendants: params?.includeDescendants ?? true,
      limit: params?.limit ?? 30,
    }),
    requestOptions,
  )
  return Array.isArray(res?.items) ? res.items : []
}

export function search(params: Record<string, string | number | boolean | undefined | null>) {
  const result = new URLSearchParams()
  for (const [k, v] of Object.entries(params)) {
    if (v !== undefined && v !== null && v !== '') result.set(k, String(v))
  }
  const text = result.toString()
  return text ? '?' + text : ''
}

export function taskError(e: unknown) {
  if (!(e instanceof ApiError)) return '网络连接中断，请恢复连接后重试。'
  const fields: Record<string, string> = {
    title: '标题',
    assigneeId: '负责人',
    dueDate: '截止日期',
    plannedStartDate: '计划开始日',
    estimatedPoints: '预估点数',
    pointsDelta: '消耗点数',
    references: '资料关联',
    note: '进展或原因',
    noteFormat: '动态格式',
    descriptionFormat: '说明格式',
    tags: '标签',
    attachmentIds: '任务附件',
    attachments: '任务附件',
    eventAttachmentIds: '动态附件',
    to: '目标状态',
    projectId: '所属项目',
    repositoryUrl: 'Git 仓库',
    commit: '提交 SHA',
    columns: '列设置',
    pageSize: '每页条数',
    page: '页码',
    groupBy: '分组方式',
  }
  const problem = e as ApiError & { field?: string; error?: string }
  if (e.status === 401) return '登录已失效，请重新登录。'
  if (e.status === 403 || e.status === 404) return '当前账号无法访问此项目或资料，请重新核对权限。'
  if (e.status === 412) return '任务已被更新。请核对最新版本，再决定是否提交。'
  if (problem.error === 'no_changes') return '尚无变更可保存。'
  if (problem.error === 'points_underflow') return '冲正点数不能超过当前已消耗点数。'
  if (problem.error === 'invalid_transition') return '当前状态不支持此操作，请核对任务状态。'
  if (problem.error === 'transition_role_forbidden') return '当前角色无权执行此状态流转。'
  if (problem.field) return '请检查' + (fields[problem.field] ?? problem.field) + '。'
  return e.message
}

export function normalizeGitRepositoryUrl(raw: string): string {
  const trimmed = raw.trim()
  if (!trimmed) return ''
  let candidate = trimmed
  if (/^ssh:\/\//i.test(trimmed)) {
    const sshMatch = trimmed.match(/^ssh:\/\/(?:git@)?([^/?#\s@]+)(\/[^?#\s@]+)$/i)
    if (sshMatch) {
      const host = sshMatch[1]!.replace(/:\d+$/, '').toLowerCase()
      candidate = `https://${host}${sshMatch[2]}`
    }
  } else if (!trimmed.includes('://')) {
    const scpMatch = trimmed.match(/^git@([^/?#\s@:]+):([^/?#\s@][^?#\s@]*)$/)
    if (scpMatch) {
      candidate = `https://${scpMatch[1]!.toLowerCase()}/${scpMatch[2]}`
    }
  }
  if (/^https:\/\//i.test(candidate)) {
    try {
      const parsed = new URL(candidate)
      if (!parsed.search && !parsed.hash) {
        let path = parsed.pathname.replace(/\/+$/, '')
        if (/\.git$/i.test(path)) path = path.slice(0, -4)
        if (path.length > 1 && !path.endsWith('/') && !path.includes('//')) {
          return `${parsed.origin}${path}`
        }
      }
    } catch {
      return trimmed
    }
  }
  return trimmed
}

export function gitReferenceExternalUrl(r: ReferenceView): string | undefined {
  const source = r.permalink || r.repositoryUrl
  if (!source) return
  try {
    const url = new URL(source)
    if (url.protocol !== 'https:') return
    if (r.permalink || !r.commit) return url.href
    const gitlab = url.hostname.split('.').includes('gitlab')
    if (url.hostname !== 'github.com' && !gitlab) return url.href
    // Use unscoped /commit/ and /blob/ paths so both legacy GitLab (e.g. 10.8.x without /-/)
    // and modern GitLab (12.7+ / gitlab.com, which permanently redirects /commit & /blob) work.
    const prefix = url.pathname.replace(/\/$/, '') + '/'
    url.pathname =
      prefix + (r.path ? 'blob/' : 'commit/') + r.commit + (r.path ? '/' + r.path.split('/').map(encodeURIComponent).join('/') : '')
    if (r.path && r.lineStart) url.hash = 'L' + r.lineStart + (r.lineEnd ? '-' + (gitlab ? '' : 'L') + r.lineEnd : '')
    return url.href
  } catch {
    return
  }
}

export function referenceName(r: ReferenceView) {
  if (!r.accessible) return r.label || '受限资料'
  if (r.kind === 'document') return r.name || '关联文档'
  if (r.kind === 'git') {
    return [
      r.repositoryUrl,
      r.commit?.slice(0, 12),
      r.path,
      r.lineStart ? 'L' + r.lineStart + (r.lineEnd ? '–' + r.lineEnd : '') : '',
    ].filter(Boolean).join(' · ')
  }
  return [r.component, r.version, r.environment, r.outcome, r.isVoided ? '已作废' : ''].filter(Boolean).join(' · ')
}

export function nextStatuses(status: Status): Status[] {
  if (status === 'done' || status === 'canceled') return ['in_progress', 'todo']
  return status === 'todo' ? ['in_progress', 'done', 'canceled'] : ['todo', 'done', 'canceled']
}

export function timestamp(value: string) {
  return new Intl.DateTimeFormat('zh-CN', { timeZone: 'Asia/Shanghai', dateStyle: 'short', timeStyle: 'short' }).format(new Date(value))
}

export function formatDateTime(value?: string | null): string {
  if (!value) return '—'
  const d = new Date(value)
  if (Number.isNaN(d.getTime())) return '—'
  const parts = new Intl.DateTimeFormat('zh-CN', {
    timeZone: 'Asia/Shanghai',
    year: 'numeric',
    month: '2-digit',
    day: '2-digit',
    hour: '2-digit',
    minute: '2-digit',
    hour12: false,
  }).formatToParts(d)
  const get = (t: string) => parts.find(p => p.type === t)?.value ?? ''
  return `${get('year')}-${get('month')}-${get('day')} ${get('hour')}:${get('minute')}`
}

export function formatShortDate(day?: string | null): string {
  if (!day) return '—'
  return day.length >= 10 ? day.slice(5, 10) : day
}

export function avatarChar(name?: string | null): string {
  const clean = (name ?? '').trim()
  if (!clean) return '?'
  return Array.from(clean)[0] ?? '?'
}

export function avatarTone(seed?: string | null): string {
  const text = seed ?? ''
  let hash = 0
  for (let i = 0; i < text.length; i += 1) hash = (hash * 31 + text.charCodeAt(i)) | 0
  const tones = ['tone-teal', 'tone-blue', 'tone-violet', 'tone-amber', 'tone-emerald']
  return tones[Math.abs(hash) % tones.length]!
}

export function normalizeTagInput(raw: string): string {
  return raw.trim().replace(/^#+/, '').trim()
}

export function normalizeTagKey(raw: string): string {
  return normalizeTagInput(raw).normalize('NFC').toLowerCase()
}

export function formatFileSize(bytes: number): string {
  if (!Number.isFinite(bytes) || bytes < 0) return '0 B'
  if (bytes < 1024) return `${bytes} B`
  if (bytes < 1024 * 1024) return `${(bytes / 1024).toFixed(bytes < 10 * 1024 ? 1 : 0)} KB`
  return `${(bytes / (1024 * 1024)).toFixed(bytes < 10 * 1024 * 1024 ? 1 : 0)} MB`
}

// A lost response reuses its key. A changed intent gets a fresh key, and If-Match is deliberately independent.
export function commandKeys() {
  let previous = '', key = ''
  return (path: string, body: Record<string, unknown>) => {
    const signature = JSON.stringify([path, body])
    if (signature !== previous) { key = randomUuid(); previous = signature }
    return key
  }
}

export function dateAt(day: string, shift: number) {
  const d = new Date(day + 'T00:00:00Z')
  d.setUTCDate(d.getUTCDate() + shift)
  return d.toISOString().slice(0, 10)
}

export function windowFor(day: string, unit: 'week' | 'month', offset = 0) {
  const d = new Date(day + 'T00:00:00Z')
  if (unit === 'week') {
    const start = dateAt(day, -((d.getUTCDay() + 6) % 7) + offset * 7)
    return { from: start, to: dateAt(start, 6) }
  }
  d.setUTCDate(1)
  d.setUTCMonth(d.getUTCMonth() + offset)
  const from = d.toISOString().slice(0, 10)
  d.setUTCMonth(d.getUTCMonth() + 1, 0)
  return { from, to: d.toISOString().slice(0, 10) }
}
