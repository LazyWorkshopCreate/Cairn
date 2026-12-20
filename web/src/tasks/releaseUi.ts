import type { Status, TaskKey } from './tasksApi'

export interface ReleaseKey {
  projectId: string
  releaseId: string
  resultId?: string
}

export type ReleaseMode = 'create' | 'record' | 'correct' | 'void-result' | 'void-release'

export interface ReleaseEnvironmentSummary {
  environment: string
  action: string
  outcome: string
  occurredAt: string
}

export interface ReleaseSummary extends ReleaseKey {
  projectName: string
  component: string
  version: string
  siteId?: string
  siteTitle?: string
  siteRestricted: boolean
  registeredAt: string
  registeredBy: string
  registeredByDisplayName?: string
  voidedByDisplayName?: string
  channel: string
  voidedAt?: string | null
  voidReason?: string
  webUrl: string
  latestEnvironments?: ReleaseEnvironmentSummary[]
}

export interface ReleaseEntry extends ReleaseKey {
  entryId: string
  kind: string
  seq: number
  actorId: string
  actorDisplayName?: string
  channel: string
  recordedAt: string
  environment?: string
  action?: string
  outcome?: string
  occurredAt?: string
  ciUrl?: string
  note?: string
  rollbackToReleaseId?: string
  attemptKey?: string
  correctionReason?: string
  replacesVoidId?: string
  supersedesId?: string
  isVoided: boolean
  isSuperseded: boolean
  webUrl: string
}

export interface ReleaseDetail extends ReleaseSummary {
  latestResults: ReleaseEntry[]
  linkedTasks: (TaskKey & {
    title: string
    status: Status
    projectName: string
    resultIds: string[]
    linksWholeRelease: boolean
  })[]
  totalLinkedTasks: number
  nextTaskCursor: string | null
}

export const releaseList = (scope: string) => '/v1/projects/' + encodeURIComponent(scope) + '/software-releases'
export const releasePath = (key: ReleaseKey) => releaseList(key.projectId) + '/' + encodeURIComponent(key.releaseId)
export const actions: Record<string, string> = { deploy: '部署', rollback: '回滚' }
export const outcomes: Record<string, string> = { succeeded: '成功', failed: '失败' }
export const entries: Record<string, string> = { result: '发布结果', void: '作废结果', void_release: '作废版本' }
export const modeNames: Record<ReleaseMode, string> = {
  create: '登记版本',
  record: '登记发布结果',
  correct: '更正发布结果',
  'void-result': '作废发布结果',
  'void-release': '作废版本',
}

export function envTone(action?: string, outcome?: string): 'ok' | 'warn' | 'fail' {
  if (outcome === 'failed') return 'fail'
  if (action === 'rollback') return 'warn'
  return 'ok'
}

export function envSummaryText(item: Pick<ReleaseEnvironmentSummary, 'environment' | 'action' | 'outcome'>): string {
  const act = actions[item.action] ?? item.action
  const out = outcomes[item.outcome] ?? item.outcome
  return `${item.environment} · ${act}${out}`
}
