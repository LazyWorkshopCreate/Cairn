import { ref, shallowRef } from 'vue'
import { api, type FileNode } from '../api'
import { TreeGenerationGuard } from './requestGuards'

export type FileLocation = Pick<FileNode, 'id' | 'path'> & Partial<Pick<FileNode, 'kind'>>
type LevelItem = Omit<FileNode, 'path' | 'isLeaf' | 'parentId'> & { hasChildren: boolean }
type LevelResponse = { parentId: string; nodes: LevelItem[] }

/** A 与 B 使用同一份按层级懒加载的树。null 代表旧代次，[] 才是空目录。 */
export function createFileLevels(workspaceId: string) {
  const guard = new TreeGenerationGuard()
  guard.setWorkspace(workspaceId)
  const rootId = ref('')
  const roots = shallowRef<FileNode[]>([])
  const known = new Map<string, FileNode>()
  const levels = new Map<string, Promise<FileNode[] | null>>()
  const details = new Map<string, Promise<FileNode | null>>()

  function reset(workspace: string) {
    guard.setWorkspace(workspace)
    guard.invalidate()
    rootId.value = ''
    roots.value = []
    known.clear()
    levels.clear()
    details.clear()
  }

  async function fetchLevel(parent: FileLocation | null): Promise<FileNode[] | null> {
    const token = guard.token()
    const suffix = parent ? `?parentId=${encodeURIComponent(parent.id)}` : ''
    try {
      const data = await api<LevelResponse>(`/v1/workspaces/${token.workspaceId}/files/tree${suffix}`)
      if (!guard.isCurrent(token)) return null
      if (parent && data.parentId !== parent.id) throw new Error('目录已变化，请刷新后重试。')
      const rows = data.nodes.map(({ hasChildren, ...item }) => ({
        ...item, parentId: data.parentId,
        path: parent ? `${parent.path}/${item.name}` : item.name,
        isLeaf: !hasChildren,
      }))
      for (const row of rows) known.set(row.id, row)
      if (!parent) {
        rootId.value = data.parentId
        roots.value = rows
      }
      return rows
    } catch (cause) {
      if (!guard.isCurrent(token)) return null
      levels.delete(parent?.id ?? '')
      throw cause
    }
  }

  function read(parent: FileLocation | null): Promise<FileNode[] | null> {
    const key = parent?.id ?? ''
    let request = levels.get(key)
    if (!request) {
      request = fetchLevel(parent)
      levels.set(key, request)
    }
    return request
  }

  /** 从深链接进入时，父级类型和返回上层的操作共用一次节点详情读取。 */
  function resolve(location: FileLocation) {
    const cached = known.get(location.id)
    if (cached) return Promise.resolve(cached)
    const existing = details.get(location.id)
    if (existing) return existing
    const pending = fetchDetail(location)
    details.set(location.id, pending)
    return pending
  }

  async function fetchDetail(location: FileLocation): Promise<FileNode | null> {
    const token = guard.token()
    try {
      const detail = await api<Omit<FileNode, 'isLeaf'>>(
        `/v1/workspaces/${token.workspaceId}/files/nodes/${encodeURIComponent(location.id)}`,
      )
      if (!guard.isCurrent(token)) return null
      if (detail.id !== location.id || !detail.parentId) throw new Error('无法定位目录，请刷新后重试。')
      const node = { ...detail, path: detail.path || location.path, isLeaf: false }
      known.set(node.id, node)
      return node
    } catch (cause) {
      if (!guard.isCurrent(token)) return null
      throw cause
    } finally {
      if (guard.isCurrent(token)) details.delete(location.id)
    }
  }

  return { workspace: () => guard.token().workspaceId, rootId, roots, read, lookup: (id: string) => known.get(id), resolve, reset }
}

export type FileLevels = ReturnType<typeof createFileLevels>

export function containingLevel(node: FileNode): FileLocation | null {
  const separator = node.path.lastIndexOf('/')
  return separator < 0 || !node.parentId ? null : { id: node.parentId, path: node.path.slice(0, separator) }
}
