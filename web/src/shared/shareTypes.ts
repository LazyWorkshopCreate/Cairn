export interface ShareLinkRecord {
  id: string
  url: string
  workspaceId?: string
  fileNodeId?: string
  workspaceName?: string
  nodeName?: string | null
  scope?: 'workspace' | 'subtree' | 'page'
  label?: string | null
  codeVersion?: number
  updatedAt?: string | null
  createdAt?: string
  expiresAt?: string | null
  pausedAt?: string | null
  disabledAt?: string | null
  requiresCode: boolean
  includeSubpages: boolean
}
