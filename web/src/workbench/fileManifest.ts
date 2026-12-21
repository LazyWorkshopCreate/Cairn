import { api, ApiError, type FileNode } from '../api'

export type SummaryNode = FileNode & { generatedSummary?: string }
type SnapshotNode = Omit<FileNode, 'parentId' | 'isLeaf' | 'path'> & {
  parentId: string | null
  sortOrder: number
  revision?: { id: string } | null
  generated?: { summary?: string | null } | null
}
type Snapshot = { workspaceId: string; nodes: SnapshotNode[] }

const invalid = '文件清单与当前空间不一致或目录不完整，请刷新后重试。'
const tooLarge = '此空间较大，请按目录浏览或使用搜索。'

/** 只保留导航所需字段。根和纯目录参与路径构建，不作为文件展示。 */
export function manifestFiles(snapshot: Snapshot, workspace: string): SummaryNode[] {
  if (!snapshot || snapshot.workspaceId !== workspace || !Array.isArray(snapshot.nodes)) throw new Error(invalid)
  const ids = new Set<string>()
  const children = new Map<string, SnapshotNode[]>()
  let root: string | undefined
  for (const node of snapshot.nodes) {
    if (!node?.id || typeof node.id !== 'string' || ids.has(node.id)) throw new Error(invalid)
    ids.add(node.id)
    if (node.parentId === null) {
      if (root || node.kind !== 0 || node.name !== '') throw new Error(invalid)
      root = node.id
      continue
    }
    if (!node.parentId || typeof node.name !== 'string' || !node.name || node.name === '.' || node.name === '..'
      || /[/\\\0]/.test(node.name) || ![0, 1, 2, 3, 4].includes(node.kind)
      || typeof node.description !== 'string' || !Array.isArray(node.tags) || !Number.isSafeInteger(node.treeVersion)) {
      throw new Error(invalid)
    }
    const rows = children.get(node.parentId)
    if (rows) rows.push(node)
    else children.set(node.parentId, [node])
  }
  if (!root) throw new Error(invalid)
  let visited = 1
  const files: SummaryNode[] = []
  function walk(parentId: string, prefix: string, depth: number) {
    const entries = children.get(parentId)
    if (!entries) return
    if (depth > 64) throw new Error(invalid)
    // 清单已按父节点、sortOrder、名称排序。相同次序保留服务端的名称排序。
    for (const item of entries) {
      visited++
      const { id, name, description, kind, tags, treeVersion, currentRevisionId } = item
      const path = prefix ? `${prefix}/${name}` : name
      const isLeaf = !children.has(id)
      if (kind !== 0) {
        if (!isLeaf && (kind === 3 || kind === 4)) throw new Error(invalid)
        const text = item.generated?.summary
        const generatedSummary = currentRevisionId && currentRevisionId === item.revision?.id && typeof text === 'string'
          ? text.trim() : undefined
        files.push({ id, parentId, name, path, kind, treeVersion, isLeaf, currentRevisionId, tags, description, generatedSummary })
      }
      walk(id, path, depth + 1)
    }
  }
  walk(root, '', 1)
  // 孤儿链或环无法从唯一根遍历到，拒绝把残缺快照当成全部文件。
  if (visited !== ids.size) throw new Error(invalid)
  return files
}

export async function readManifestFiles(workspace: string, signal: AbortSignal) {
  try {
    const snapshot = await api<Snapshot>(`/v1/workspaces/${workspace}/sync/manifest`, {
      networkOnly: true, cache: 'no-store', signal, isCurrentSession: () => !signal.aborted,
    })
    signal.throwIfAborted()
    return manifestFiles(snapshot, workspace)
  } catch (cause) {
    if ((cause instanceof ApiError && cause.status === 413) || String(cause).includes('12 MB 本地交互上限')) {
      throw new Error(tooLarge)
    }
    throw cause
  }
}
