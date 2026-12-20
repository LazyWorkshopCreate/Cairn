import { inject, type InjectionKey } from 'vue'
import { ApiError, raw } from '../api'
import type { ProjectTreeResponse } from './projectUi'

type ConfirmedProjectTree = () => ProjectTreeResponse

export function createProjectTreeReader() {
  let snapshot: { tag: string | null; tree: ProjectTreeResponse } | undefined
  let session = 0
  let latestRequest = 0
  let latestRead: Promise<ConfirmedProjectTree> | undefined

  function clear() {
    session++
    snapshot = undefined
    latestRead = undefined
  }

  function ensureSession(currentSession: number) {
    if (currentSession !== session) throw new ApiError(401, '登录状态已变化，请重新读取项目。')
  }

  function confirmedTree(currentSession: number): ConfirmedProjectTree {
    // A view must confirm the session at the point it uses the tree, after the async reads settle.
    return () => {
      ensureSession(currentSession)
      return snapshot!.tree
    }
  }

  function supersedingRead(currentSession: number, request: number) {
    ensureSession(currentSession)
    return request === latestRequest ? undefined : latestRead
  }

  async function requestTree(currentSession: number, request: number): Promise<ConfirmedProjectTree> {
    const previous = snapshot
    let response: Response
    try {
      response = await raw('/v1/projects/tree', {
        networkOnly: true,
        headers: previous?.tag ? { 'If-None-Match': previous.tag } : undefined,
      })
    } catch (error) {
      const newer = supersedingRead(currentSession, request)
      if (newer) return newer
      throw error
    }
    ensureSession(currentSession)
    if ([401, 403, 404].includes(response.status)) {
      clear()
      throw await ApiError.from(response)
    }
    const newer = supersedingRead(currentSession, request)
    if (newer) return newer
    if (response.status === 304 && previous?.tag) return confirmedTree(currentSession)
    if (!response.ok) {
      const error = await ApiError.from(response)
      const newer = supersedingRead(currentSession, request)
      if (newer) return newer
      throw error
    }
    const tree = await response.json() as ProjectTreeResponse
    const latest = supersedingRead(currentSession, request)
    if (latest) return latest
    snapshot = { tag: response.headers.get('ETag'), tree }
    return confirmedTree(currentSession)
  }

  function read(): Promise<ConfirmedProjectTree> {
    latestRead = requestTree(session, ++latestRequest)
    return latestRead
  }

  return { read, clear }
}

export const projectTreeReaderKey: InjectionKey<ReturnType<typeof createProjectTreeReader>> = Symbol('project tree reader')

export function useProjectTreeReader() {
  return inject(projectTreeReaderKey, createProjectTreeReader, true)
}
