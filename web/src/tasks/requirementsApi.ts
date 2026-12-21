import { randomUuid } from '../shared/uuid'
import { api } from '../api'
import { search, type AttachmentView, type RichTextFormat, type Row } from './tasksApi'

export type RequirementStatus = 'draft' | 'active' | 'completed' | 'canceled'
export type RequirementPriority = 'low' | 'medium' | 'high' | 'urgent'

export const REQUIREMENT_STATUS_LABELS: Record<RequirementStatus, string> = {
  draft: '草稿',
  active: '进行中',
  completed: '已完成',
  canceled: '已取消',
}

export const REQUIREMENT_PRIORITY_LABELS: Record<RequirementPriority, string> = {
  low: '低',
  medium: '中',
  high: '高',
  urgent: '紧急',
}

export interface RequirementKey {
  projectId: string
  requirementId: string
}

export interface RequirementDocRef {
  referenceId?: string
  workspaceId: string
  nodeId: string
  accessible?: boolean
  name?: string | null
  webUrl?: string | null
}

export interface RequirementOwner { id: string; displayName: string }
export interface RequirementSummary extends RequirementKey {
  projectName: string
  title: string
  status: RequirementStatus
  priority: RequirementPriority
  ownerId: string | null
  ownerDisplayName: string
  owners?: RequirementOwner[]
  targetDate: string | null
  tags: string[]
  createdAt: string
  updatedAt: string
  closedAt: string | null
  version: number
  etag: string
  webUrl: string
  taskCount: number
  openTaskCount: number
  doneTaskCount: number
  canceledTaskCount: number
  overdueTaskCount: number
  estimatedPoints: number
  spentPoints: number
  remainingPoints: number
  completionPercent: number
  attachmentCount?: number
}

export function requirementOwners(row: RequirementSummary): RequirementOwner[] {
  return row.owners ?? (row.ownerId ? [{ id: row.ownerId, displayName: row.ownerDisplayName }] : [])
}

export interface RequirementDetail extends RequirementSummary {
  description: string
  descriptionFormat: RichTextFormat
  createdBy: string
  createdByDisplayName: string
  closedBy: string | null
  closedByDisplayName: string | null
  canWrite: boolean
  documentReferences: RequirementDocRef[]
  attachments?: AttachmentView[]
  tasks: Row[]
}

export interface RequirementListResult {
  items: RequirementSummary[]
  totalCount: number
  page: number
  pageSize: number
  ungroupedTaskCount: number
  canCreateRequirement: boolean
}

export interface RequirementReceipt {
  projectId: string
  requirementId: string
  appliedVersion: number
  etag: string
  webUrl: string
  affectedTaskCount?: number
}

export const requirementPath = (scope: string) =>
  '/v1/projects/' + encodeURIComponent(scope) + '/requirements'

export const requirementDetailPath = (key: RequirementKey) =>
  `${requirementPath(key.projectId)}/${encodeURIComponent(key.requirementId)}`

export function listRequirements(
  scope: string,
  params: {
    status?: string
    priority?: string
    ownerId?: string
    q?: string
    includeDescendants?: boolean
    page?: number
    pageSize?: number
  } = {},
  signal?: AbortSignal,
) {
  return api<RequirementListResult>(requirementPath(scope) + search(params), { networkOnly: true, signal })
}

export function readRequirement(key: RequirementKey) {
  return api<RequirementDetail>(requirementDetailPath(key), { networkOnly: true })
}

export function createRequirement(projectId: string, body: Record<string, unknown>) {
  return api<RequirementReceipt>(requirementPath(projectId), {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(body),
  })
}

export function updateRequirement(key: RequirementKey, ifMatch: string, body: Record<string, unknown>) {
  return api<RequirementReceipt>(requirementDetailPath(key), {
    method: 'PATCH',
    headers: { 'Content-Type': 'application/json', 'If-Match': ifMatch },
    body: JSON.stringify(body),
  })
}

export function attachRequirementTasks(
  key: RequirementKey,
  taskIds: string[],
  allowReassign = false,
) {
  return api<RequirementReceipt>(`${requirementDetailPath(key)}/tasks/attach`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({
      clientRequestId: randomUuid(),
      taskIds,
      allowReassign,
    }),
  })
}

export function detachRequirementTasks(key: RequirementKey, taskIds: string[]) {
  return api<RequirementReceipt>(`${requirementDetailPath(key)}/tasks/detach`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({
      clientRequestId: randomUuid(),
      taskIds,
    }),
  })
}

export function deleteRequirement(key: RequirementKey, ifMatch: string) {
  return api<void>(requirementDetailPath(key), {
    method: 'DELETE',
    headers: { 'If-Match': ifMatch },
  })
}
