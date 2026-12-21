import { randomUuid } from './shared/uuid'
import { ApiError, raw } from './api'

/** 服务端 Tag(Guid) 为 "<32 位 N 格式>"，查询参数用带连字符的标准 UUID。 */
export function revisionFromTag(tag: string): string {
  const hex = tag.replace(/^"|"$/g, '').replace(/-/g, '')
  if (!/^[0-9a-fA-F]{32}$/.test(hex)) return ''
  return `${hex.slice(0, 8)}-${hex.slice(8, 12)}-${hex.slice(12, 16)}-${hex.slice(16, 20)}-${hex.slice(20)}`
}

export type AnchorState = 'unanchored' | 'anchored' | 'moved' | 'orphaned'
export type ThreadState = 'open' | 'resolved' | 'archived'

export const ANCHOR_STATES: readonly AnchorState[] = ['unanchored', 'anchored', 'moved', 'orphaned']
export const THREAD_STATES: readonly ThreadState[] = ['open', 'resolved', 'archived']

function normalizeEnum<T extends string>(value: unknown, values: readonly T[], fallback: T): T {
  if (typeof value === 'number' && Number.isInteger(value)) {
    return values[value] ?? fallback
  }
  if (typeof value === 'string') {
    const normalized = value.trim().toLowerCase()
    if ((values as readonly string[]).includes(normalized)) {
      return normalized as T
    }
    const index = Number(normalized)
    if (normalized !== '' && Number.isInteger(index) && index >= 0 && index < values.length) {
      return values[index]
    }
  }
  return fallback
}

/** 将服务端枚举（整数或大小写字符串）归一化为前端 AnchorState。 */
export function normalizeAnchorState(value: unknown): AnchorState {
  return normalizeEnum(value, ANCHOR_STATES, 'unanchored')
}

/** 将服务端枚举（整数或大小写字符串）归一化为前端 ThreadState。 */
export function normalizeThreadState(value: unknown): ThreadState {
  return normalizeEnum(value, THREAD_STATES, 'open')
}

export function normalizeDiscussionThread(thread: DiscussionThread): DiscussionThread {
  return {
    ...thread,
    state: normalizeThreadState(thread.state),
    anchorState: normalizeAnchorState(thread.anchorState),
  }
}

export interface AnchorRequest {
  kind: 'none' | 'text_quote'
  exact?: string
  prefix?: string
  suffix?: string
  start?: number
  end?: number
  blockKey?: string
  coordinateUnit: 'unicode-code-point'
  normalizationProfile: 'kb-nt-v1'
}

export interface DiscussionComment {
  id: string
  threadId?: string | null
  authorDisplayName: string
  isOwn: boolean
  body: string
  deleted: boolean
  deletionKind?: number | null
  createdAt: string
  editedAt?: string | null
  version: number
}

export interface DiscussionThread {
  id: string
  state: ThreadState
  anchorState: AnchorState
  anchorKind: number
  sourceRevisionId: string
  version: number
  createdAt: string
  lastActivityAt: string
  resolvedAt?: string | null
  anchor: {
    kind: 'none' | 'text_quote'
    exact: string | null
    start: number | null
    end: number | null
    blockKey: string | null
  }
  resolvedStart: number | null
  resolvedEnd: number | null
  resolvedBlockKey: string | null
  resolvedBlockStart: number | null
  quoteExcerpt: string
  commentCount: number
  comments: DiscussionComment[] | null
  /** 前端本地：是否已高亮定位成功，仅用于界面提示，不上报服务端。 */
  highlightResolved?: boolean
}

export interface DiscussionList {
  revisionId: string
  items: DiscussionThread[]
  nextCursor: string | null
  unresolvedCount: number
  orphanedCount: number
  partial: boolean
}

const base = (workspaceId: string, nodeId: string) =>
  `/v1/workspaces/${workspaceId}/files/nodes/${nodeId}/discussions`

const MESSAGES: Record<string, string> = {
  revision_conflict: '文档已有新版本，请刷新预览后再操作。',
  comment_version_conflict: '这条评论已被更新，请刷新后重试。',
  anchor_not_found: '选中的内容已不在当前版本中，请重新选取。',
  anchor_ambiguous: '这段内容在文档中出现多次，请扩大选区以包含更多上下文。',
  anchor_mismatch: '选区位置与内容不一致，请重新选取。',
  anchor_block_missing: '选区所在的段落已变化，请重新选取。',
  anchor_unsupported_kind: '暂不支持这种批注方式。',
  comment_forbidden: '当前角色不能执行此操作。',
  comment_body_invalid: '评论内容为空或包含不支持的字符。',
  comment_body_too_large: '评论内容超过长度上限。',
  thread_state_conflict: '讨论状态已变化，请刷新后重试。',
  discussion_rate_limited: '操作过于频繁或讨论数量已达上限，请稍后重试。',
  moderation_confirmation_required: '请确认删除他人的评论。',
  invalid_expected_revision: '缺少版本条件，请刷新后重试。',
  invalid_csrf: '安全令牌失效，请刷新页面。'
}

export function discussionMessage(status: number, code: string): string {
  if (MESSAGES[code]) return MESSAGES[code]
  if (status === 403) return '当前角色不能执行此操作。'
  if (status === 404) return '讨论不存在或无权查看。'
  if (status === 412) return '内容已被更新，请刷新后重试。'
  if (status === 413) return '内容超过大小上限。'
  if (status === 422) return '提交的内容不符合要求。'
  if (status === 429) return '操作过于频繁，请稍后重试。'
  return `请求失败（${status}）`
}

async function request<T>(path: string, init: RequestInit): Promise<T> {
  const response = await raw(path, init)
  if (!response.ok) {
    let code = ''
    try { code = (await response.json() as { error?: string }).error ?? '' } catch { /* 响应体可能为空 */ }
    throw new ApiError(response.status, discussionMessage(response.status, code))
  }
  if (response.status === 204) return undefined as T
  return response.json() as Promise<T>
}

const json = (body: unknown): RequestInit => ({
  method: 'POST',
  headers: { 'Content-Type': 'application/json', 'X-Client-Comment-Id': randomUuid() },
  body: JSON.stringify(body)
})

export async function listDiscussions(workspaceId: string, nodeId: string, revision: string,
  state: 'open' | 'resolved' | 'all' = 'open',
  options?: { sourceRevisionId?: string | null; signal?: AbortSignal }): Promise<DiscussionList> {
  const query = new URLSearchParams({ revision, state, include: 'true' })
  if (options?.sourceRevisionId) query.set('sourceRevisionId', options.sourceRevisionId)
  const data = await request<DiscussionList>(`${base(workspaceId, nodeId)}?${query}`, { method: 'GET', signal: options?.signal })
  return { ...data, items: data.items.map(normalizeDiscussionThread) }
}

export async function createDiscussion(workspaceId: string, nodeId: string, revisionId: string,
  body: string, anchor: AnchorRequest | null): Promise<DiscussionThread> {
  const thread = await request<DiscussionThread>(base(workspaceId, nodeId),
    json({ revisionId, body, anchor: anchor ?? { kind: 'none', coordinateUnit: 'unicode-code-point', normalizationProfile: 'kb-nt-v1' } }))
  return normalizeDiscussionThread(thread)
}

export function replyDiscussion(workspaceId: string, nodeId: string, threadId: string,
  body: string): Promise<DiscussionComment> {
  return request<DiscussionComment>(`${base(workspaceId, nodeId)}/${threadId}/comments`, json({ body }))
}

export function editComment(workspaceId: string, nodeId: string, threadId: string,
  commentId: string, body: string, version: number): Promise<DiscussionComment> {
  return request<DiscussionComment>(`${base(workspaceId, nodeId)}/${threadId}/comments/${commentId}`, {
    method: 'PATCH',
    headers: { 'Content-Type': 'application/json', 'If-Match': `"c${version}"` },
    body: JSON.stringify({ body })
  })
}

export function deleteComment(workspaceId: string, nodeId: string, threadId: string,
  commentId: string, version: number, moderation: boolean): Promise<void> {
  const headers: Record<string, string> = { 'If-Match': `"c${version}"` }
  if (moderation) headers['X-Moderation-Confirmed'] = 'true'
  return request<void>(`${base(workspaceId, nodeId)}/${threadId}/comments/${commentId}`,
    { method: 'DELETE', headers })
}

export function setThreadState(workspaceId: string, nodeId: string, threadId: string,
  action: 'resolve' | 'reopen' | 'archive', version: number): Promise<unknown> {
  return request(`${base(workspaceId, nodeId)}/${threadId}/state`, {
    method: 'PATCH',
    headers: { 'Content-Type': 'application/json', 'If-Match': `"t${version}"` },
    body: JSON.stringify({ action })
  })
}

export function reanchorThread(workspaceId: string, nodeId: string, threadId: string,
  revisionId: string, anchor: AnchorRequest, version: number): Promise<unknown> {
  return request(`${base(workspaceId, nodeId)}/${threadId}/anchor`, {
    method: 'PATCH',
    headers: { 'Content-Type': 'application/json', 'If-Match': `"t${version}"` },
    body: JSON.stringify({ revisionId, anchor })
  })
}

export function anchorStateLabel(state: AnchorState): string {
  return state === 'orphaned' ? '原文已改动'
    : state === 'moved' ? '位置已变化'
      : state === 'anchored' ? '已定位' : '整篇讨论'
}
