import { invoke } from '@tauri-apps/api/core'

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
  /** 因同节点前项未确认或依赖未完成而延后的操作数（SOL-R2-08）。 */
  deferred?: number
  retryAfterSeconds?: number | null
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

export async function localSearch(query: string, limit = 50): Promise<{ nodeId: string; workspaceId: string; name: string; snippet: string }[]> {
  return invoke('local_search', { query, limit })
}

export async function setOfflineWorkspaces(ids: string[]): Promise<void> {
  await invoke('sync_set_offline_workspaces', { ids })
}

/** 把未写回的本地草稿导出到用户选择的目录（权限撤销后唯一的取回通道）。 */
export async function exportSyncDrafts(workspaceId: string): Promise<number> {
  return invoke<number>('export_drafts', { workspaceId })
}
