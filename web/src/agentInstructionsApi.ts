import { api } from './api'

export const agentRuleLimit = 20_000
export type AgentResourceKind = 'workspace' | 'project' | 'site'
export type AgentRuleTemplateKind = AgentResourceKind
const collections = { workspace: 'workspaces', project: 'projects', site: 'sites' } as const

export interface AncestorAgentInstructions {
  projectId: string
  projectName: string
  depth: number
  content: string
  version: number
  updatedAt: string
  updatedByDisplayName?: string | null
}

export interface ResourceAgentInstructions {
  resourceKind: AgentResourceKind
  resourceId: string
  resourceName: string
  content: string
  hasContent: boolean
  version: number
  etag: string
  canEdit: boolean
  updatedAt?: string | null
  updatedByDisplayName?: string | null
  inherited: AncestorAgentInstructions[]
  truncatedAncestors: (Pick<AncestorAgentInstructions, 'projectId' | 'projectName' | 'depth' | 'version'>
    & { runeLength: number })[]
}

export interface AgentRuleTemplate {
  id: string
  templateKey?: string | null
  resourceKind: AgentRuleTemplateKind
  category: string
  name: string
  description: string
  sortOrder: number
  isEnabled: boolean
  isBuiltIn: boolean
  isCustomized: boolean
  baselineVersion?: number | null
  hasBaselineUpdate: boolean
  version: number
  etag: string
  updatedAt: string
  updatedByDisplayName?: string | null
  content?: string
}

export interface AgentRuleTemplatePage {
  items: AgentRuleTemplate[]
  total: number
  page: number
  pageSize: number
  canManage: boolean
  deletedBuiltIns?: DeletedAgentRuleTemplate[]
}

export type DeletedAgentRuleTemplate = Pick<AgentRuleTemplate,
  'id' | 'resourceKind' | 'category' | 'name' | 'description' | 'version' | 'etag'>
  & { templateKey: string; deletedAt: string }
export type AgentRuleTemplateDraft = Pick<AgentRuleTemplate,
  'resourceKind' | 'name' | 'category' | 'description' | 'sortOrder' | 'isEnabled'> & { content: string }

const instructionsPath = (kind: AgentResourceKind, id: string) =>
  `/v1/${collections[kind]}/${encodeURIComponent(id)}/agent-instructions`

export const getAgentInstructions = (kind: AgentResourceKind, id: string, signal?: AbortSignal) =>
  api<ResourceAgentInstructions>(instructionsPath(kind, id), { networkOnly: true, signal })

export const putAgentInstructions = (kind: AgentResourceKind, id: string, content: string, etag: string) =>
  api<ResourceAgentInstructions>(instructionsPath(kind, id), {
    method: 'PUT',
    headers: { 'Content-Type': 'application/json', 'If-Match': etag },
    body: JSON.stringify({ content }),
    networkOnly: true,
  })

export const getAgentRuleTemplates = (query: URLSearchParams, signal?: AbortSignal) =>
  api<AgentRuleTemplatePage>('/v1/agent-rule-templates?' + query, { networkOnly: true, signal })

export const getAgentRuleTemplate = (id: string, signal?: AbortSignal) =>
  api<AgentRuleTemplate>('/v1/agent-rule-templates/' + encodeURIComponent(id), { networkOnly: true, signal })

export const agentRuleTemplateLabels: Record<AgentRuleTemplateKind, string> = {
  workspace: '知识库', project: '项目', site: '站点',
}

const templatePath = '/v1/agent-rule-templates'

export const saveAgentRuleTemplate = (draft: AgentRuleTemplateDraft, existing?: Pick<AgentRuleTemplate, 'id' | 'etag'>) =>
  api<AgentRuleTemplate>(existing ? templatePath + '/' + encodeURIComponent(existing.id) : templatePath, {
    method: existing ? 'PUT' : 'POST',
    headers: { 'Content-Type': 'application/json', ...(existing ? { 'If-Match': existing.etag } : {}) },
    body: JSON.stringify(draft),
    networkOnly: true,
  })

export const deleteAgentRuleTemplate = (item: Pick<AgentRuleTemplate, 'id' | 'etag'>) =>
  api<void>(templatePath + '/' + encodeURIComponent(item.id), {
    method: 'DELETE', headers: { 'If-Match': item.etag }, networkOnly: true,
  })

export const resetAgentRuleTemplate = (item: Pick<AgentRuleTemplate, 'id' | 'etag'>) =>
  api<AgentRuleTemplate>(templatePath + '/' + encodeURIComponent(item.id) + '/reset', {
    method: 'POST', headers: { 'If-Match': item.etag }, networkOnly: true,
  })

export const restoreAgentRuleTemplate = (item: Pick<DeletedAgentRuleTemplate, 'templateKey' | 'etag'>) =>
  api<AgentRuleTemplate>(templatePath + '/built-in/' + encodeURIComponent(item.templateKey) + '/restore', {
    method: 'POST', headers: { 'If-Match': item.etag }, networkOnly: true,
  })

const beijingDate = new Intl.DateTimeFormat('en-CA', {
  timeZone: 'Asia/Shanghai', year: 'numeric', month: '2-digit', day: '2-digit',
})

export function applyAgentRuleTemplate(template: string, resourceName: string, now = new Date()) {
  const dateParts = beijingDate.formatToParts(now)
  const date = ['year', 'month', 'day'].map(part => dateParts.find(item => item.type === part)?.value).join('-')
  const unresolved = new Set<string>()
  const content = template.replace(/\{\{([^{}]+)\}\}/g, (literal: string, name: string) => {
    if (name === 'resourceName') return resourceName.replace(/[\r\n\u0085\u2028\u2029]+/g, ' ')
    if (name === 'date') return date
    unresolved.add(literal)
    return literal
  })
  return { content, unresolved: [...unresolved] }
}

export const countAgentRuleRunes = (content: string) => Array.from(content).length
