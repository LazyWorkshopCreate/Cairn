import { invoke } from '@tauri-apps/api/core'

export interface ConflictItem {
  id: string
  workspaceId: string
  nodeId: string
  kind: string
  baseRevisionId: string | null
  localSha256: string | null
  serverRevisionId: string | null
  resolution: string | null
  /** 冲突节点当前文件名，用于生成类型正确的副本/改名默认值。 */
  fileName: string
}

export type ConflictAction = 'keep_server' | 'keep_local' | 'save_copy'

/** 另存副本可选目标目录；根目录项也携带真实的根节点 ID。 */
export interface ConflictDestination {
  nodeId: string
  name: string
}

export interface ConflictContents {
  conflictId: string
  nodeId: string
  fileName: string
  kind: number
  conflictKind: string
  baseRevisionId: string | null
  localSha256: string | null
  serverRevisionId: string | null
  baseText: string | null
  localText: string | null
  serverText: string | null
  /** 原父目录是否仍存在且可写；远端子树删除后为 false。 */
  parentAvailable?: boolean
  /** 原父目录 ID；null 表示原本位于工作空间根目录。 */
  parentId?: string | null
  /** 活动可写目录（含根目录），供另存副本选择。 */
  destinations?: ConflictDestination[]
}

export async function listConflicts(workspaceId: string): Promise<ConflictItem[]> {
  return invoke<ConflictItem[]>('list_conflicts', { workspaceId })
}

export async function readConflictContents(
  workspaceId: string,
  conflictId: string,
): Promise<ConflictContents> {
  return invoke<ConflictContents>('read_conflict_contents', { workspaceId, conflictId })
}

export function defaultConflictCopyName(
  fileName: string | null | undefined,
  nodeId: string,
): string {
  const shortId = nodeId.slice(0, 8)
  const trimmed = fileName?.trim()
  if (trimmed) {
    const dot = trimmed.lastIndexOf('.')
    if (dot > 0) {
      return `${trimmed.slice(0, dot)}-冲突副本-${shortId}${trimmed.slice(dot)}`
    }
  }
  return `冲突副本-${shortId}.md`
}

export async function resolveConflict(
  id: string,
  action: ConflictAction,
  workspaceId: string,
  copyName?: string,
  parentId?: string | null
): Promise<void> {
  await invoke('resolve_conflict', {
    id,
    action,
    workspaceId,
    copyName: copyName ?? null,
    parentId: parentId ?? null
  })
}

export function conflictLabel(kind: string): string {
  return ({
    content: '正文在别处被修改',
    remote_deleted: '服务端已删除该节点',
    local_delete_remote_edit: '离线删除时服务端有新正文',
    name_taken: '同级出现同名节点',
    structure: '目录结构已变化',
    permission: '权限已变化',
    legacy_ambiguous_baseline: '旧版升级前离线修改，需确认覆盖方式',
    corrupt_blob: '本地草稿正文损坏或丢失',
    invalid: '本地数据无法写回'
  } as Record<string, string>)[kind] ?? kind
}
