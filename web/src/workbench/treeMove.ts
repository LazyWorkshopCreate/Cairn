import { canHaveChildNodes } from './fileKind'

export interface TreePositionNode {
  id: string
  name: string
  path: string
  kind: number
  parentId?: string | null
  treeVersion: number
}

export interface MoveNodePositionResult {
  treeVersion: number
  referencesMayBreak: boolean
}

export function isInvalidMoveTarget(
  movingNode: Pick<TreePositionNode, 'id' | 'path'>,
  targetParent: Pick<TreePositionNode, 'id' | 'path' | 'kind'>,
): boolean {
  if (!canHaveChildNodes(targetParent.kind)) return true
  if (targetParent.id === movingNode.id) return true
  if (targetParent.path === movingNode.path) return true
  if (movingNode.path && targetParent.path.startsWith(`${movingNode.path}/`)) return true
  return false
}

export function computeSiblingReorderBeforeId(
  siblings: readonly Pick<TreePositionNode, 'id'>[],
  nodeId: string,
  direction: 'up' | 'down',
): { ok: boolean; beforeId: string | null } {
  const index = siblings.findIndex(item => item.id === nodeId)
  if (index < 0) return { ok: false, beforeId: null }
  if (direction === 'up') {
    if (index === 0) return { ok: false, beforeId: null }
    return { ok: true, beforeId: siblings[index - 1].id }
  }
  if (index >= siblings.length - 1) return { ok: false, beforeId: null }
  const nextAnchor = siblings[index + 2]
  return { ok: true, beforeId: nextAnchor ? nextAnchor.id : null }
}

export function computeDropPosition(
  dragging: Pick<TreePositionNode, 'id'>,
  target: Pick<TreePositionNode, 'id' | 'path' | 'parentId'>,
  type: 'before' | 'after' | 'inner',
  siblings: readonly Pick<TreePositionNode, 'id'>[],
  rootId: string,
): { parentId: string; parentPath: string; beforeId: string | null } {
  const parentId = type === 'inner' ? target.id : target.parentId ?? rootId
  const parentPath = type === 'inner'
    ? target.path
    : target.path.split('/').slice(0, -1).join('/')
  let beforeId: string | null = null
  if (type === 'before') {
    beforeId = target.id
  } else if (type === 'after') {
    const targetIdx = siblings.findIndex(item => item.id === target.id)
    const afterSibling = targetIdx >= 0
      ? siblings.slice(targetIdx + 1).find(item => item.id !== dragging.id)
      : undefined
    beforeId = afterSibling?.id ?? null
  }
  return { parentId, parentPath, beforeId }
}

export async function moveNodePosition(params: {
  fetcher: (path: string, init?: RequestInit) => Promise<Response>
  workspaceId: string
  node: Pick<TreePositionNode, 'id' | 'treeVersion'>
  parentId: string
  beforeId: string | null
}): Promise<MoveNodePositionResult> {
  const response = await params.fetcher(
    `/v1/workspaces/${params.workspaceId}/files/nodes/${params.node.id}/position`,
    {
      method: 'PATCH',
      headers: {
        'Content-Type': 'application/json',
        'If-Match': `"v${params.node.treeVersion}"`,
      },
      body: JSON.stringify({
        parentId: params.parentId,
        beforeId: params.beforeId,
      }),
    },
  )
  if (!response.ok) {
    if (response.status === 409) {
      throw new Error('目标位置已存在同名文件或目录，请重命名后再移动。')
    }
    if (response.status === 412) {
      throw new Error('文件树已变化，请刷新后重试。')
    }
    if (response.status === 422) {
      throw new Error('无法移动到自身、子目录或无效位置。')
    }
    throw new Error(`移动失败（${response.status}）。`)
  }
  const payload = await response.json() as Partial<MoveNodePositionResult>
  return {
    treeVersion: Number(payload.treeVersion ?? 0),
    referencesMayBreak: Boolean(payload.referencesMayBreak),
  }
}
