import { invoke } from '@tauri-apps/api/core'

export interface CachedRevisionItem {
  id: string
  nodeId: string
  workspaceId: string
  sha256: string
  length: number
  contentType: string
  createdAt: string
  source: string
  isCurrent: boolean
  blobCached: boolean
}

export async function listCachedRevisions(
  workspaceId: string,
  nodeId: string,
): Promise<CachedRevisionItem[]> {
  return invoke<CachedRevisionItem[]>('list_cached_revisions', { workspaceId, nodeId })
}

export async function readCachedRevisionText(
  workspaceId: string,
  revisionId: string,
): Promise<string> {
  return invoke<string>('read_cached_revision_text', { workspaceId, revisionId })
}

export interface RevisionSynced {
  workspaceId: string
  nodeId: string
  localRevisionId: string
  serverRevisionId: string
  serverEtag: string
}

export function matchingRevision(revision: RevisionSynced, workspaceId: string, nodeId: string, currentTag: string) {
  const normalize = (value: string) => value.replace(/["-]/g, '').toLowerCase()
  return revision.workspaceId === workspaceId && revision.nodeId === nodeId &&
    normalize(revision.localRevisionId) === normalize(currentTag)
}
