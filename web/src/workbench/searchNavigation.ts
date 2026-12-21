import type { RouteLocationRaw } from 'vue-router'
import type { SearchHit } from '../api'

export interface SearchHitNavigationDeps {
  currentWorkspaceId: () => string
  hasWorkspace: (workspaceId: string) => boolean
  reloadWorkspaces: () => Promise<void>
  switchWorkspace: (workspaceId: string) => Promise<boolean>
  navigate: (to: RouteLocationRaw) => Promise<unknown>
}

function buildSiteRoute(hit: SearchHit): RouteLocationRaw | null {
  if (!hit.siteId) return null
  const query: Record<string, string> = { panel: 'preview' }
  if (hit.pagePath) query.pagePath = hit.pagePath
  if (hit.headingPath) query.heading = hit.headingPath
  return { name: 'sites', params: { siteId: hit.siteId }, query }
}

const CONTROL_CHAR_PATTERN = /[\u0000-\u001f\u007f]/
const SCHEME_PREFIX_PATTERN = /^[a-z][a-z0-9+.-]*:/i

/**
 * Safely appends a validated relative site `pagePath` onto a `/v1/site-previews/{siteId}/{releaseId}/` URL.
 * Rejects absolute URLs, protocol-relative paths, schemes, backslashes, queries, fragments,
 * control characters, and `.` / `..` path traversal segments.
 */
export function buildSitePreviewUrl(basePreviewUrl: string, pagePath?: string | null): string {
  const trimmed = pagePath?.trim() ?? ''
  if (!trimmed) return basePreviewUrl
  if (
    trimmed.includes('://')
    || trimmed.startsWith('//')
    || SCHEME_PREFIX_PATTERN.test(trimmed)
    || trimmed.includes('\\')
    || trimmed.includes('?')
    || trimmed.includes('#')
    || CONTROL_CHAR_PATTERN.test(trimmed)
  ) {
    return basePreviewUrl
  }

  const normalized = trimmed.replace(/^\/+/, '')
  if (!normalized) return basePreviewUrl

  const rawSegments = normalized.split('/').filter(Boolean)
  if (rawSegments.length === 0) return basePreviewUrl

  const encodedSegments: string[] = []
  for (const seg of rawSegments) {
    if (seg === '.' || seg === '..') return basePreviewUrl
    try {
      const decoded = decodeURIComponent(seg)
      if (decoded === '.' || decoded === '..' || decoded.includes('/') || decoded.includes('\\')) {
        return basePreviewUrl
      }
    } catch {
      return basePreviewUrl
    }
    encodedSegments.push(encodeURIComponent(seg))
  }

  const base = basePreviewUrl.endsWith('/') ? basePreviewUrl : `${basePreviewUrl}/`
  return `${base}${encodedSegments.join('/')}`
}

export function resolveSearchHitRoute(hit: SearchHit): RouteLocationRaw | null {
  switch (hit.type) {
    case 'site':
      return buildSiteRoute(hit)
    case 'project':
      if (!hit.projectId) return null
      return { name: 'tasks', params: { projectId: hit.projectId } }
    case 'requirement':
      if (!hit.projectId || !hit.requirementId) return null
      return {
        name: 'taskRequirementDetail',
        params: { projectId: hit.projectId, requirementId: hit.requirementId },
      }
    case 'task':
      if (!hit.projectId || !hit.taskId) return null
      return {
        name: 'taskDetail',
        params: { projectId: hit.projectId, taskId: hit.taskId },
      }
    case 'workspace':
      if (!hit.workspaceId) return null
      return { name: 'knowledge', params: { workspaceId: hit.workspaceId } }
    default: {
      if (hit.siteId) {
        return buildSiteRoute(hit)
      }
      if (hit.projectId && hit.taskId) {
        return { name: 'taskDetail', params: { projectId: hit.projectId, taskId: hit.taskId } }
      }
      if (hit.projectId && hit.requirementId) {
        return {
          name: 'taskRequirementDetail',
          params: { projectId: hit.projectId, requirementId: hit.requirementId },
        }
      }
      if (hit.workspaceId && hit.fileNodeId) {
        const query: Record<string, string> = { panel: 'preview' }
        if (hit.path) query.path = hit.path
        if (hit.headingPath) query.heading = hit.headingPath
        return {
          name: 'file',
          params: { workspaceId: hit.workspaceId, fileId: hit.fileNodeId },
          query,
        }
      }
      if (hit.workspaceId) {
        return { name: 'knowledge', params: { workspaceId: hit.workspaceId } }
      }
      return null
    }
  }
}

export async function navigateToSearchHit(
  hit: SearchHit,
  deps: SearchHitNavigationDeps,
): Promise<boolean> {
  const target = resolveSearchHitRoute(hit)
  if (!target) return false

  if (hit.workspaceId && (hit.type === 'workspace' || hit.fileNodeId)) {
    if (!deps.hasWorkspace(hit.workspaceId)) {
      await deps.reloadWorkspaces()
    }
    if (hit.workspaceId !== deps.currentWorkspaceId()) {
      const switched = await deps.switchWorkspace(hit.workspaceId)
      if (!switched) return false
    }
  }

  await deps.navigate(target)
  return true
}
