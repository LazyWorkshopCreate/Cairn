import { api, raw } from '../api'
import { openExternal } from '../desktop/bridge'
import { sessionStatus } from '../desktop/session'
import { isDesktopShell, resolveServerUrl } from '../platform'
import { buildSitePreviewUrl } from '../workbench/searchNavigation'

type Role = 1 | 2 | 3 | 4
export type SiteTab = 'basic' | 'csp' | 'agent' | 'releases' | 'index' | 'public'
export type PublicMode = 'private' | 'links' | 'direct'
export interface SiteCspPolicy { allowWasm: boolean; allowWorkers: boolean; allowSelfFrames: boolean;
  scriptOrigins: string[]; connectOrigins: string[] }
export interface Site {
  id: string
  title: string
  description: string
  tags: string[]
  metadataVersion: number
  isPublic: boolean
  publicLinksOnly: boolean
  currentReleaseId: string | null
  role: Role
  customSubdomain?: string | null
  customSubdomainActive?: boolean
  siteUrl?: string | null
  defaultSiteUrl?: string | null
  wildcardDomainSuffix?: string | null
  wildcardEnabled?: boolean
  cspPolicy?: SiteCspPolicy
  ownerUserId?: string
  ownerDisplayName?: string
  canManage?: boolean
  isOwner?: boolean
  canDelete?: boolean
  canManageVisibility?: boolean
  canManageDomainAndCsp?: boolean
}
export interface Release { id: string; createdAt: string; fileCount: number }

export function activeServerPublicMode(site: Site): PublicMode {
  if (!site.isPublic) return 'private'
  return site.publicLinksOnly ? 'links' : 'direct'
}

const accessModes = {
  private: { icon: 'lock', label: '私有', help: '仅所有者可以查看。' },
  links: { icon: 'link', label: '短链接', help: '访客需要有效的短链接，部分链接还需授权码。' },
  direct: { icon: 'globe', label: '直接公开', help: '访客可以直接打开站点。' },
} as const

export function siteAccess(site: Site) {
  return accessModes[activeServerPublicMode(site)]
}

export function releaseTag(id: string) { return `"${id.replaceAll('-', '')}"` }

export async function restoreSiteRelease(siteId: string, currentId: string, targetId: string) {
  const response = await raw(`/v1/sites/${siteId}/releases/${targetId}/restore`, {
    method: 'POST', headers: { 'If-Match': releaseTag(currentId) },
  })
  if (response.status === 412) throw new Error('当前发布版本已变更。请刷新发布记录后重试。')
  if (!response.ok) throw new Error(`回滚失败（${response.status}）。请刷新发布记录后重试。`)
}

/** The preview cookie is scoped to the selected release in the current browser. */
export async function previewSiteRelease(
  siteId: string, releaseId: string, historical: boolean, pagePath = '', signal?: AbortSignal,
) {
  const path = historical ? `/releases/${releaseId}/preview` : '/preview'
  const result = await api<{ url: string; releaseId: string }>(`/v1/sites/${siteId}${path}`, { method: 'POST', signal })
  if (result.releaseId && result.releaseId !== releaseId) throw new Error('当前发布版本已变更。请刷新发布记录。')
  return buildSitePreviewUrl(result.url, pagePath)
}

/** Current visits use the server's one-time visit URL, historical previews stay in the paired browser. */
export async function openSiteInBrowser(siteId: string, isCurrent: () => boolean, preview?: () => Promise<string>) {
  const desktop = isDesktopShell()
  const popup = desktop ? null : window.open('', '_blank')
  if (popup) popup.opener = null
  try {
    const url = preview ? await preview() : (await api<{ url: string }>(`/v1/sites/${siteId}/visit`, { method: 'POST' })).url
    if (!isCurrent()) { popup?.close(); return }
    if (desktop) {
      const origin = (await sessionStatus()).server
      if (isCurrent()) await openExternal(resolveServerUrl(url, origin))
    } else if (popup) popup.location.href = url
    else location.assign(url)
  } catch (cause) {
    popup?.close()
    throw cause
  }
}
