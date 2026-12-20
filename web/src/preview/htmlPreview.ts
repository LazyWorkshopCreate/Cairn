import { api } from '../api'

export const HTML_PREVIEW_BRIDGE_CHANNEL = 'vk-html-preview'
export const HTML_PREVIEW_MIN_HEIGHT = 160
export const HTML_PREVIEW_MAX_HEIGHT = 20000

export type HtmlPreviewChannel = 'viewer_isolated' | 'sanitized_only'
export type HtmlPreviewScanState = 'none' | 'pending' | 'complete' | 'failed'
export type HtmlPreviewFallbackReason =
  | 'restricted'
  | 'high_risk_content'
  | 'scan_pending'
  | 'scan_failed'
  | 'viewer_origin_unconfigured'
  | 'external_resources'
  | 'asset_limit_exceeded'
  | 'file_too_large'
  | null
export type HtmlPreviewViewMode = 'interactive' | 'annotated'

export interface HtmlPreviewFinding {
  source: string
  category: string
  ruleId?: string | null
  reason: string
  evidence?: string | null
}

export interface HtmlPreviewMeta {
  workspaceId: string
  nodeId: string
  revisionId: string
  isRestricted: boolean
  scanState: HtmlPreviewScanState
  securityRiskLevel: 'none' | 'high'
  securityCategories: string[]
  securityFindings: HtmlPreviewFinding[]
  hasRelativeAssets: boolean
  resolvedAssetCount: number
  unresolvedAssetCount: number
  recommendedChannel: HtmlPreviewChannel
  viewerAvailable: boolean
  fallbackReason: HtmlPreviewFallbackReason
}

export interface HtmlPreviewTicketResponse {
  ticket: string
  viewerOrigin: string
  viewerEntryUrl: string
  expiresAt: string
  revisionId: string
  bridgeNonce: string
}

export interface HtmlPreviewSrcdocHeightMessage {
  channel: typeof HTML_PREVIEW_BRIDGE_CHANNEL
  nonce: string
  type: 'height'
  height: number
}

export function createBridgeNonce(): string {
  const bytes = new Uint8Array(16)
  if (typeof globalThis.crypto?.getRandomValues === 'function') {
    globalThis.crypto.getRandomValues(bytes)
  } else {
    for (let i = 0; i < bytes.length; i++) {
      bytes[i] = Math.floor(Math.random() * 256)
    }
  }
  return Array.from(bytes, b => b.toString(16).padStart(2, '0')).join('')
}

export function clampPreviewHeight(raw: unknown): number | null {
  if (typeof raw !== 'number' || !Number.isFinite(raw) || raw <= 0) return null
  return Math.round(Math.min(HTML_PREVIEW_MAX_HEIGHT, Math.max(HTML_PREVIEW_MIN_HEIGHT, raw)))
}

export function isValidSrcdocBridgeMessage(
  event: MessageEvent,
  expectedWindow: Window | null | undefined,
  expectedNonce: string,
): HtmlPreviewSrcdocHeightMessage | null {
  if (!expectedWindow || !expectedNonce) return null
  if (event.source !== expectedWindow) return null
  if (event.origin !== 'null') return null
  const data = event.data as Record<string, unknown> | null | undefined
  if (!data || typeof data !== 'object') return null
  if (data.channel !== HTML_PREVIEW_BRIDGE_CHANNEL) return null
  if (data.nonce !== expectedNonce || data.type !== 'height') return null
  const height = clampPreviewHeight(data.height)
  if (height === null) return null
  return {
    channel: HTML_PREVIEW_BRIDGE_CHANNEL,
    nonce: expectedNonce,
    type: 'height',
    height,
  }
}

export function getHtmlPreviewMeta(
  workspaceId: string,
  nodeId: string,
  revisionId?: string | null,
): Promise<HtmlPreviewMeta> {
  const query = revisionId ? `?revision=${encodeURIComponent(revisionId)}` : ''
  return api<HtmlPreviewMeta>(
    `/v1/workspaces/${encodeURIComponent(workspaceId)}/files/nodes/${encodeURIComponent(nodeId)}/html-preview-meta${query}`,
  )
}

export function issueHtmlPreviewTicket(
  workspaceId: string,
  nodeId: string,
  options: { revisionId?: string | null; bridgeNonce: string; theme: 'light' | 'dark' },
): Promise<HtmlPreviewTicketResponse> {
  return api<HtmlPreviewTicketResponse>(
    `/v1/workspaces/${encodeURIComponent(workspaceId)}/files/nodes/${encodeURIComponent(nodeId)}/html-preview-tickets`,
    {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({
        revisionId: options.revisionId ?? null,
        bridgeNonce: options.bridgeNonce,
        theme: options.theme,
      }),
    },
  )
}

