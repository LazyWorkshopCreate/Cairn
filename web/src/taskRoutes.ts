import type { LocationQuery } from 'vue-router'

export const projectUuidPattern = '[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}'
const uuid = new RegExp(`^${projectUuidPattern}$`)

export function withoutTaskOverlay(query: LocationQuery): LocationQuery {
  const base = { ...query }
  for (const key of ['task', 'taskProject', 'release', 'releaseProject', 'result', 'requirement', 'requirementProject']) delete base[key]
  return base
}

export function isTaskId(value: unknown): value is string {
  return typeof value === 'string' && uuid.test(value)
}

export function documentReferencePath(workspaceId: unknown, nodeId: unknown): string {
  if (!isTaskId(workspaceId) || !isTaskId(nodeId)) return ''
  return `/knowledge/${workspaceId}/file/${nodeId}`
}

export function isTaskReturnPath(path: string): boolean {
  if (path === '/tasks') return true
  const [, section, scope, view, id, ...extra] = path.split('/')
  if (section !== 'tasks' || (scope !== 'all' && !isTaskId(scope))) return false
  if (view === 'analytics') {
    if (id === undefined) return true
    return (id === 'reports' || id === 'dashboards') && extra.length === 1 && isTaskId(extra[0])
  }
  if (view === 'attachments') return extra.length === 0 && isTaskId(scope) && isTaskId(id)
  if (extra.length) return false
  if (view === 'releases' || view === 'requirements') return id === undefined || (scope !== 'all' && isTaskId(id))
  return scope !== 'all' && id === undefined && (view === undefined || isTaskId(view))
}
