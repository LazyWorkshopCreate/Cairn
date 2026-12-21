import { FormFieldError } from '../shared/formValidation'
import { ref, type InjectionKey, type Ref } from 'vue'
import { api, ApiError } from '../api'
import { commandKeys, taskError, type Choice } from './tasksApi'
export const projectActionTarget: InjectionKey<Ref<HTMLElement | undefined>> = Symbol('projectActionTarget')

export interface ProjectResource {id:string|null;name:string|null;accessible:boolean;webUrl?:string}
export interface ProjectNode extends Choice {
  parentId: string | null
  description: string
  ownerUserId: string
  ownerDisplayName?: string
  metadataVersion: number
  etag: string
  myRole: number
  canWrite: boolean
  canManage: boolean
  isOwner?: boolean
  canArchive?: boolean
  isNameOnly?: boolean
  canCreateChild?: boolean
  effectiveWorkspaces: ProjectResource[]
  effectiveSites: ProjectResource[]
  webUrl: string
  openTaskCount?: number | null

}
export type ProjectFormMode = 'create' | 'edit' | 'archive' | 'view' | 'agent-rules'
export interface ProjectTreeResponse {
  canCreateTopLevel: boolean
  canBrowseDirectory?: boolean
  nodes: ProjectNode[]
  totalOpenTaskCount?: number
}
export interface ResourceChoices {workspaces:ProjectResource[];sites:ProjectResource[];inheritedWorkspaceIds:string[];inheritedSiteIds:string[]}
export function projectsInScope<T extends {id: string; parentId: string | null}>(projects: T[], scope: string): T[] {
  if (scope === 'all') return projects
  const children = new Map<string | null, T[]>()
  for (const project of projects) {
    const siblings = children.get(project.parentId) ?? []
    siblings.push(project)
    children.set(project.parentId, siblings)
  }
  const root = projects.find(project => project.id === scope)
  const members = root ? [root] : []
  for (let i = 0; i < members.length; i++)
    for (const child of children.get(members[i]!.id) ?? []) members.push(child)
  return members
}
export const projectPath=(id:string)=>'/v1/projects/'+encodeURIComponent(id)
export function projectError(cause: unknown): string {
  if (cause instanceof ApiError && cause.status === 412) return '项目已在其他窗口更新，请重新打开编辑。'
  return taskError(cause)
}
type WriteIntent={path:string;method:string;body:Record<string,unknown>;tag?:string}
export function useCommand<T>() {
  const busy = ref(false)
  const uncertain = ref(false)
  const conflict = ref(false)
  const error = ref('')
  const errorField = ref('')
  const keyFor = commandKeys()
  let last: (Omit<WriteIntent, 'body'> & { body: string }) | undefined
  let generation = 0

  async function send(build: () => WriteIntent) {
    if (busy.value || conflict.value) return
    const submission = generation
    const retrying = uncertain.value
    busy.value = true
    error.value = ''
    errorField.value = ''
    try {
      if (!retrying || !last) {
        const intent = build()
        const clientRequestId = keyFor(intent.method + ' ' + intent.path, intent.body)
        last = { ...intent, body: JSON.stringify({ ...intent.body, clientRequestId }) }
      }
      const { path, method, body, tag } = last
      const result = await api<T>(path, {
        method, body,
        headers: { 'Content-Type': 'application/json', ...(tag ? { 'If-Match': tag } : {}) },
      })
      if (submission !== generation) return
      uncertain.value = false
      return result
    } catch (cause) {
      if (submission !== generation) return
      const apiError = cause instanceof ApiError
      uncertain.value = !!last && (!(cause instanceof Error) || cause instanceof TypeError
        || apiError && (cause.status === 0 || cause.status >= 500))
      conflict.value = apiError && cause.status === 412
      error.value = uncertain.value ? '提交结果待核对，可恢复连接后按原请求重试。'
        : cause instanceof Error && !apiError ? cause.message : projectError(cause)
      if (!uncertain.value && (cause instanceof FormFieldError || apiError) && cause.field)
        errorField.value = cause.field
      if (retrying && apiError && [403, 404].includes(cause.status)) {
        uncertain.value = true
        errorField.value = ''
        error.value = '当前权限无法复核原回执。提交结果待核对，请关闭后查看项目。'
      }
    } finally {
      if (submission === generation) busy.value = false
    }
  }

  function reset() {
    generation++
    busy.value = false
    uncertain.value = false
    conflict.value = false
    error.value = ''
    errorField.value = ''
    last = undefined
  }

  return { busy, uncertain, conflict, error, errorField, send, reset }
}
