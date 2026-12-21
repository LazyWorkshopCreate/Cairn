import MarkdownIt from 'markdown-it'
import previewStyleUrl from '../preview/documentEnhancer.css?url&no-inline'
import { sanitizeHtmlWithDom } from '../preview/domSanitize'
import { markdownBreakTagPlugin } from '../preview/markdownBreakTag'
import { markdownMathPlugin } from './markdownMath'

/** 预览 iframe 的 sandbox：绝不添加 allow-scripts（§9.3、§10.1）。 */
/** 弹窗与下载许可需与响应 CSP、浏览器预览 iframe 双侧一致（codex review R2）。 */
/**
 * C4 / D7：桌面本地预览（srcdoc）本期**不注入** `data-kb-block`，也不挂载宿主侧批注层。
 * 讨论面板在桌面客户端在线模式下仍可用（可发整篇评论、回复、解决）；离线时明确提示
 * 「需联网查看讨论」，不缓存、不排队、不显示过期数据。若以后要支持本地预览选区批注，
 * 必须在 DOMPurify 之后再等价注入块标识，且仍不放宽 ALLOWED_ATTR / CSP（ADR-0003 A6/A12）。
 */
export const PREVIEW_SANDBOX = 'allow-same-origin allow-popups allow-popups-to-escape-sandbox allow-downloads'

const ALLOWED_TAGS = new Set([
  'a', 'article', 'blockquote', 'br', 'code', 'dd', 'del', 'div', 'dl', 'dt', 'em',
  'figcaption', 'figure', 'footer', 'h1', 'h2', 'h3', 'h4', 'h5', 'h6', 'header',
  'hr', 'i', 'img', 'li', 'main', 'ol', 'p', 'pre', 's', 'section', 'span', 'strong',
  'table', 'tbody', 'td', 'th', 'thead', 'tr', 'u', 'ul'
])
const ALLOWED_ATTR = new Set(['href', 'src', 'alt', 'title', 'class', 'colspan', 'rowspan'])

/** 相对图片引用是否可安全交给本地资产协议：拒绝绝对路径、反斜杠、查询/片段、
 * 冒号与控制字符，以及 `.`/`..` 段（协议侧同样拒绝，避免拼接后逃出节点目录）。 */
export function validImageReference(reference: string): boolean {
  return !!reference
    && !reference.startsWith('/')
    && !reference.includes('\\')
    && !/[?#:%]/.test(reference)
    && !/[\u0000-\u001f\u007f]/.test(reference)
    && !reference.split('/').some(segment => segment === '' || segment === '.' || segment === '..')
}

/**
 * 把引用规范成磁盘路径：Markdown 渲染会把空格等字符编码成 %XX，而收集阶段拿到的是
 * 源文档里的原始写法，两边必须对齐才能命中内联图（§9.2）。
 * 解码失败、或解码后仍含 %（双重编码）的一律放弃，不做二次解码。
 *
 * `allow_parent` 为真时允许 `..` 段：文档常以 `../images/a.png` 引用同级目录的图片，
 * 这类引用由调用方相对文档目录规范化后再取图（越界会被拒绝）；仅为内联取图服务，
 * 不能用于拼接本地协议地址。
 */
export function decodeImageReference(reference: string, allow_parent = false): string | null {
  const valid = (value: string): boolean => allow_parent
    ? !!value
      && !value.startsWith('/')
      && !value.includes('\\')
      && !/[?#:%]/.test(value)
      && !/[\u0000-\u001f\u007f]/.test(value)
      && !value.split('/').some(segment => segment === '' || segment === '.')
    : validImageReference(value)
  if (!/%[0-9a-fA-F]{2}/.test(reference)) {
    return valid(reference) ? reference : null
  }
  try {
    const decoded = decodeURIComponent(reference)
    return valid(decoded) ? decoded : null
  } catch { return null }
}

/** 相对图片路径校验：`assetBase` 为空表示当前空间没有本地离线副本，
 * 此时不渲染相对图片，避免留下必然 404 的断链（§7.1）。 */
export function safeImageUrl(reference: string, assetBase: string): string | null {
  if (!assetBase || !decodeImageReference(reference)) return null
  return assetBase + reference
}

/**
 * 收集文档里引用的相对图片，供调用方通过已认证通道逐张取回并内联（§9.2）。
 * Markdown 取 `![alt](path)`，HTML 取 `<img src="path">`；返回值统一为解码后的路径。
 * 允许 `..`：调用方会用文档路径规范化，越出工作空间才丢弃。
 */
export function collectImageReferences(source: string, kind: number): string[] {
  const found = new Set<string>()
  if (kind === 2) {
    // 先取整个 <img ...> 标签再解析属性：直接全文搜 src= 会把 data-src 也算进来。
    for (const tag of source.matchAll(/<img\b([^>]*)>/gi)) {
      const attribute = /(?:^|\s)src\s*=\s*(["'])([^"']*)\1/i.exec(tag[1])
      if (!attribute) continue
      const reference = decodeImageReference(attribute[2], true)
      if (reference) found.add(reference)
    }
  } else {
    // 两种合法写法：`![alt](path)` 与 `![alt](<path with space>)`。
    for (const match of source.matchAll(
      /!\[[^\]]*\]\(\s*(?:<([^>]*)>|([^)\s]+))(?:\s+"[^"]*")?\s*\)/g)) {
      const reference = decodeImageReference(match[1] ?? match[2], true)
      if (reference) found.add(reference)
    }
  }
  return [...found]
}

const SAFE_INLINED_IMAGE = /^data:image\/(?:png|jpeg|gif|webp);base64,[A-Za-z0-9+/=]+$/i

function resolveSafeImage(
  reference: string,
  assetBase: string,
  images: Record<string, string>
): string | null {
  const normalized = decodeImageReference(reference, true)
  const inlined = (normalized ? images[normalized] : undefined) ?? images[reference]
  if (inlined && SAFE_INLINED_IMAGE.test(inlined)) return inlined
  return safeImageUrl(reference, assetBase)
}

function isSafeHttpsUrl(value: string): boolean {
  try {
    return new URL(value).protocol === 'https:'
  } catch {
    return false
  }
}

function finalizeSanitizedDom(container: Element, assetBase: string, images: Record<string, string>): void {
  for (const image of Array.from(container.querySelectorAll('img'))) {
    const reference = image.getAttribute('src') ?? ''
    const safeUrl = resolveSafeImage(reference, assetBase, images)
    if (safeUrl) image.setAttribute('src', safeUrl)
    else image.removeAttribute('src')
  }
  for (const anchor of Array.from(container.querySelectorAll('a'))) {
    const href = anchor.getAttribute('href') ?? ''
    if (isSafeHttpsUrl(href)) {
      anchor.setAttribute('rel', 'noopener noreferrer')
      anchor.setAttribute('target', '_blank')
    } else {
      anchor.removeAttribute('href')
      anchor.removeAttribute('rel')
      anchor.removeAttribute('target')
    }
  }
}

/** CSP 需要同时允许两种协议形态：WKWebView 用自定义 scheme，WebView2 用 localhost 形式。 */
export function assetCspSources(assetBase: string): string[] {
  if (!assetBase) return []
  const sources = new Set([assetBase])
  const windows = assetBase.replace(
    /^cairn-asset:\/\/localhost\//,
    'http://cairn-asset.localhost/'
  )
  if (windows !== assetBase) sources.add(windows)
  const mac = assetBase.replace(
    /^http:\/\/cairn-asset\.localhost\//,
    'cairn-asset://localhost/'
  )
  if (mac !== assetBase) sources.add(mac)
  return [...sources]
}

/**
 * 本地预览渲染（§9.3）：Markdown 禁原始 HTML；HTML 先取 body；DOM 树级清洗 + DOMPurify；
 * 相对图片优先用已内联的 data URL，其次改写为本地自定义协议；生成带 strict CSP 的 srcdoc 外壳。
 */
export function renderPreviewHtml(
  source: string,
  kind: number,
  theme: 'light' | 'dark' | 'system' = 'light',
  assetBase = 'cairn-asset://localhost/',
  images: Record<string, string> = {},
  wide = false
): string {
  const markdown = new MarkdownIt({ html: false, linkify: false, breaks: false })
    .use(markdownMathPlugin)
    .use(markdownBreakTagPlugin)
  const raw = kind === 2 ? source : markdown.render(source)
  const safe = sanitizeHtmlWithDom(raw, {
    allowedTags: ALLOWED_TAGS,
    allowedAttributes: ALLOWED_ATTR,
    forbidTags: ['script', 'style', 'svg', 'noscript', 'template', 'iframe'],
    allowAria: false,
    onPostProcess: container => finalizeSanitizedDom(container, assetBase, images)
  })
  const cspSources = assetCspSources(assetBase)
  const csp = "default-src 'none'; script-src 'none'; style-src 'self'; font-src 'self'; " +
    `img-src ${cspSources.map(source => `${source} `).join('')}data:; ` +
    "connect-src 'none'; object-src 'none'; base-uri 'none'; form-action 'none'"
  return `<!doctype html><html lang="zh-CN" class="theme-${theme}${wide ? ' preview-wide' : ''}"><head><meta charset="utf-8" />` +
    `<meta http-equiv="Content-Security-Policy" content="${csp}" />` +
    `<link rel="stylesheet" href="/markdown-theme-${theme}.css" />` +
    `<link rel="stylesheet" href="/katex.min.css" />` +
    `<link rel="stylesheet" href="/desktop-preview.css" />` +
    // 本地 srcdoc 禁用内联样式。沿用增强器的标识，避免再插入被 CSP 拦截的 style。
    `<link id="preview-enhance-style" rel="stylesheet" href="${previewStyleUrl}" />` +
    `</head><body><article class="knowledge-preview markdown-body">${safe}</article></body></html>`
}
