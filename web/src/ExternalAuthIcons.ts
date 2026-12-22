import type { BrowserAuthProvider } from './api'

const LEGACY_OIDC_PATH = '/v1/auth/oidc/login'
const PROVIDER_LOGIN_PATTERN = /^\/v1\/auth\/oidc\/providers\/[a-z0-9](?:[a-z0-9-]{0,62}[a-z0-9])?\/login$/

export const EXTERNAL_AUTH_SVG_PATHS: Record<string, { viewBox: string; paths: string[] }> = {
  google: {
    viewBox: '0 0 24 24',
    paths: [
      'M21.35 11.1H12v3.2h5.35c-.23 1.4-1.64 4.1-5.35 4.1-3.22 0-5.85-2.66-5.85-5.95S8.78 6.5 12 6.5c1.83 0 3.06.78 3.76 1.45l2.56-2.47C16.68 3.95 14.55 3 12 3 7.03 3 3 7.03 3 12s4.03 9 9 9c5.19 0 8.63-3.65 8.63-8.79 0-.59-.07-1.04-.28-1.11z',
    ],
  },
  github: {
    viewBox: '0 0 24 24',
    paths: [
      'M12 2C6.48 2 2 6.58 2 12.23c0 4.52 2.87 8.35 6.84 9.7.5.09.68-.22.68-.49 0-.24-.01-.88-.01-1.72-2.78.62-3.37-1.37-3.37-1.37-.45-1.18-1.11-1.5-1.11-1.5-.91-.64.07-.62.07-.62 1 .07 1.53 1.05 1.53 1.05.9 1.56 2.35 1.11 2.92.85.09-.66.35-1.11.63-1.37-2.22-.26-4.56-1.14-4.56-5.06 0-1.12.39-2.03 1.03-2.75-.1-.26-.45-1.3.1-2.71 0 0 .84-.27 2.75 1.05A9.38 9.38 0 0 1 12 6.84c.85 0 1.71.12 2.51.35 1.91-1.32 2.75-1.05 2.75-1.05.55 1.41.2 2.45.1 2.71.64.72 1.03 1.63 1.03 2.75 0 3.93-2.34 4.8-4.57 5.05.36.32.68.94.68 1.9 0 1.37-.01 2.47-.01 2.81 0 .27.18.59.69.49A10.22 10.22 0 0 0 22 12.23C22 6.58 17.52 2 12 2z',
    ],
  },
  oidc: {
    viewBox: '0 0 24 24',
    paths: [
      'M12 2a7 7 0 0 0-7 7v3H4a2 2 0 0 0-2 2v6a2 2 0 0 0 2 2h16a2 2 0 0 0 2-2v-6a2 2 0 0 0-2-2h-1V9a7 7 0 0 0-7-7zm-4 7a4 4 0 1 1 8 0v3H8V9zm4 6a1.5 1.5 0 0 1 1 2.62V19a1 1 0 1 1-2 0v-1.38A1.5 1.5 0 0 1 12 15z',
    ],
  },
}

export function externalAuthIcon(kind: string) {
  return EXTERNAL_AUTH_SVG_PATHS[kind] ?? EXTERNAL_AUTH_SVG_PATHS.oidc!
}

export function isValidAuthLoginPath(path: string): boolean {
  if (path === LEGACY_OIDC_PATH) return true
  return PROVIDER_LOGIN_PATTERN.test(path)
}

export function validatedProviderLoginUrl(loginUrl: string | null | undefined, canonicalOrigin: string): string | null {
  if (!loginUrl || typeof loginUrl !== 'string') return null
  if (isValidAuthLoginPath(loginUrl)) return loginUrl
  if (!canonicalOrigin) return null
  try {
    const origin = new URL(canonicalOrigin)
    if ((origin.protocol !== 'http:' && origin.protocol !== 'https:') || origin.origin !== canonicalOrigin)
      return null
    if (!loginUrl.startsWith(canonicalOrigin)) return null
    const path = loginUrl.slice(canonicalOrigin.length)
    return isValidAuthLoginPath(path) ? loginUrl : null
  } catch {
    return null
  }
}

export function filterValidProviders(
  providers: BrowserAuthProvider[] | undefined,
  canonicalOrigin: string,
): BrowserAuthProvider[] {
  if (!Array.isArray(providers)) return []
  const result: BrowserAuthProvider[] = []
  for (const item of providers) {
    if (!item || typeof item.slug !== 'string' || typeof item.kind !== 'string') continue
    const safeUrl = validatedProviderLoginUrl(item.loginUrl, canonicalOrigin)
    if (!safeUrl) continue
    result.push({ ...item, loginUrl: safeUrl })
  }
  return result
}

export function externalProviderButtonLabel(provider: { kind: string; displayName?: string }): string {
  if (provider.kind === 'google') return '使用 Google 登录'
  if (provider.kind === 'github') return '使用 GitHub 登录'
  const label = provider.displayName?.trim()
  return !label || label === 'OIDC' ? '使用 OIDC 登录' : `使用 ${label} 登录`
}

export function externalAuthErrorText(value: unknown): string {
  switch (value) {
    case 'access_denied': return 'OIDC 登录被拒绝。此身份无法登录 Cairn。'
    case 'provider_error': return 'OIDC 登录已取消或被身份提供方拒绝。'
    case 'provider_unavailable': return '暂时无法连接身份提供方，请稍后重试。'
    case 'invalid_callback': return '登录回调无效或已过期，请重新登录。'
    case 'provider_disabled': return '该登录方式当前不可用或密钥需要重新录入。'
    case 'binding_required': return '此账号尚未绑定或未命中预授权规则。'
    case 'already_bound': return '该提供商已绑定外部身份，请先解绑后再试。'
    case 'bind_session_mismatch': return '绑定请求与当前浏览器会话不匹配，请重试。'
    case 'canonical_origin_required': return '请在规范管理域名（CanonicalOrigin）下执行此操作。'
    default: return ''
  }
}

export function authSourceBadgeLabel(
  loginMethod: string,
  providerKindOrSlug?: string | null,
  providerDisplayName?: string | null,
): string {
  if (loginMethod === 'loopback') return '本机恢复'
  if (loginMethod === 'pairing' || loginMethod === 'pairing_code') return '一次性配对'
  if (loginMethod === 'oauth' || providerKindOrSlug === 'github') return 'GitHub 登录'
  if (providerKindOrSlug === 'google') return 'Google 登录'
  if (loginMethod === 'oidc' || loginMethod === 'external_browser') {
    const name = providerDisplayName?.trim()
    return name && name !== 'OIDC' ? `OIDC · ${name}` : 'OIDC 登录'
  }
  return loginMethod
}
