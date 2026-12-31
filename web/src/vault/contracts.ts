export const types = { password: '密码', token: 'API 令牌', text: '安全文本' }
export const labels = { password: '密码', username: '用户名', url: '登录地址', notes: '备注', token: '令牌', text: '安全文本' }
export type Field = keyof typeof labels
export type Kind = keyof typeof types
export type State = 'active' | 'trashed'
export interface Item {
  id: string
  type: Kind
  title: string
  tags: string[]
  folder: string | null
  fields: Field[]
  version: number
  revision: number
  state: State
  deletedAt: string | null
  disabledAt: string | null
}
export type DiffStatus = 'unchanged' | 'changed' | 'added' | 'removed'
export interface VersionDiff {
  baseVersion: number
  targetVersion: number
  fields: { field: Field | 'title' | 'folder' | 'tags'; status: DiffStatus }[]
}
export const diffLabels = { ...labels, title: '标题', folder: '目录', tags: '标签' }
export const diffStatus: Record<DiffStatus, string> = { unchanged: '未变', changed: '已变更', added: '新增', removed: '移除' }
export interface Draft {
  type: Kind
  title: string
  folder: string
  tags: string[]
  fields: Partial<Record<Field, string>>
}
export interface Version { version: number; createdAt: string }
export interface Link { itemId: string; title: string | null; available: boolean }
export interface Audit {
  createdAt: string
  action: string
  actor: string | null
  result: string
  itemId?: string
  version?: number
  noteId?: string
  requestId?: string
  count: number
}
export interface Page<T> { items: T[]; total: number }
export interface Receipt { action: string; itemId: string; version: number; revision: number; state: string }
export interface Intent { intentId: string; expiresAt: string }
export interface Challenge { challengeId: string; expiresAt: string }
export interface CliDevice {
  authorizationId: string
  name: string | null
  authorizedAt: string | null
  grant: null | { id: string; createdAt: string; expiresAt: string; lastUsedAt: string | null }
}
export interface Deadlines { idleExpiresAt: string; expiresAt: string; confirmedUntil: string }
export interface Status extends Deadlines { recoveryIsolated: boolean; state: 'uninitialized' | 'awaiting_setup' | 'enabled'; unlocked: boolean }
export const displayDate = (date: string) => new Date(date).toLocaleString()
export const validPhrase = (value: string) => [...value].length >= 15 && [...value].length <= 128

export interface Consumer {
  source: 'Legacy' | 'Disabled' | 'VaultManaged'
  generation: number
  legacyConfigured: boolean
  grant: null | {
    id: string
    itemId: string
    version: number
    workspaceId: string | null
    siteId: string | null
    expiresAt: string
    remaining: number
    status: 'active' | 'expired' | 'exhausted' | 'revoked'
  }
}
