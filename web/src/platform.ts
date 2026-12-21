export function isMobileDevice(userAgent = navigator.userAgent): boolean {
  return /Android|iPhone|iPod|iPad|Mobile/i.test(userAgent)
    || (navigator.platform === 'MacIntel' && navigator.maxTouchPoints > 1)
}

export function isDesktopShell(): boolean {
  return (window as Window & { __CAIRN_DESKTOP__?: boolean }).__CAIRN_DESKTOP__ === true
}

/** 桌面本地壳能力（§9.4）。浏览器端全部为 false，行为保持不变。 */
export const desktopCapabilities = {
  get localShell(): boolean { return isDesktopShell() },
  get deviceLogin(): boolean { return isDesktopShell() },
  get offlineReady(): boolean { return isDesktopShell() },
  get localPreview(): boolean { return isDesktopShell() },
  get externalLinks(): boolean { return isDesktopShell() }
}

/**
 * 本地资源协议 Origin（§9.2）。WebView2 把自定义协议改写为
 * `http://cairn-asset.localhost/`，WKWebView 保持 `cairn-asset://localhost/`。
 */
export function assetOrigin(userAgent = navigator.userAgent): string {
  return /Windows/i.test(userAgent)
    ? 'http://cairn-asset.localhost/'
    : 'cairn-asset://localhost/'
}

/** Resolve a server-relative path against the paired desktop server origin or current Web origin. */
export function resolveServerUrl(pathOrUrl: string, serverOrigin?: string | null): string {
  const base = (isDesktopShell() && serverOrigin ? serverOrigin : window.location.origin)
  return new URL(pathOrUrl, base).href
}
