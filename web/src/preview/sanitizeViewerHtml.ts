import type { PreviewContentKind } from './documentEnhancer'
import { sanitizeHtmlWithDom } from './domSanitize'

const TABLE_ALLOWED_TAGS = new Set([
  'table', 'thead', 'tbody', 'tfoot', 'colgroup', 'col', 'caption',
  'tr', 'th', 'td', 'p', 'br', 'code', 'pre', 'em', 'strong', 'b', 'i',
  'u', 's', 'del', 'span', 'div', 'ul', 'ol', 'li', 'a', 'sub', 'sup'
])

const TABLE_ALLOWED_ATTR = new Set([
  'colspan', 'rowspan', 'scope', 'headers', 'align', 'valign',
  'href', 'title', 'class'
])

const DIAGRAM_ALLOWED_TAGS = new Set([
  'svg', 'g', 'path', 'rect', 'circle', 'ellipse', 'line', 'polyline', 'polygon',
  'text', 'tspan', 'defs', 'marker', 'clippath', 'mask', 'pattern',
  'lineargradient', 'radialgradient', 'stop', 'title', 'desc',
  'foreignobject', 'div', 'span', 'p', 'br', 'b', 'strong', 'i', 'em', 'code',
  'ul', 'ol', 'li'
])

const DIAGRAM_FORBID_TAGS = [
  'script', 'iframe', 'object', 'embed', 'form', 'input', 'textarea', 'select',
  'button', 'img', 'audio', 'video', 'source', 'use', 'a', 'link', 'meta', 'base'
]

/** 隔离 srcdoc 里额外放行 SVG 内嵌 <style>，让 Mermaid 主题/描边/节点填充保持原样。 */
const DIAGRAM_SRCDOC_ALLOWED_TAGS = new Set([...DIAGRAM_ALLOWED_TAGS, 'style'])

const DIAGRAM_ALLOWED_ATTR = new Set([
  'id', 'class', 'xmlns', 'viewbox', 'width', 'height', 'x', 'y', 'x1', 'y1',
  'x2', 'y2', 'cx', 'cy', 'r', 'rx', 'ry', 'dx', 'dy', 'd', 'points',
  'transform', 'preserveaspectratio', 'fill', 'fill-opacity', 'fill-rule',
  'stroke', 'stroke-width', 'stroke-opacity', 'stroke-dasharray', 'stroke-linecap',
  'stroke-linejoin', 'opacity', 'markerwidth', 'markerheight', 'markerunits',
  'refx', 'refy', 'orient', 'marker-start', 'marker-mid', 'marker-end',
  'text-anchor', 'dominant-baseline', 'font-family', 'font-size', 'font-weight',
  'clip-path', 'mask', 'offset', 'stop-color', 'stop-opacity', 'role', 'style'
])

const SAFE_DATA_IMAGE_PATTERN = /^data:image\/(?:png|jpeg|gif|webp);base64,[A-Za-z0-9+/=]+$/i
const SAFE_CSS_FRAGMENT_URL_PATTERN = /^#[A-Za-z0-9_-]+$/
// CSS 反斜杠转义（如 `u\72 l(...)`）、@import、expression、image-set 与 cross-fade 均可绕过朴素 URL 匹配，一律拒绝整段样式。
const DANGEROUS_CSS_PATTERN = /(?:@import\b|expression\s*\(|image-set\s*\(|-webkit-image-set\s*\(|cross-fade\s*\()/i
const CSS_URL_TOKEN_PATTERN = /url\s*\(\s*([^)]*?)\s*\)/gi

function hasUnsafeCssValue(value: string): boolean {
  if (value.includes('\\')) return true
  if (DANGEROUS_CSS_PATTERN.test(value)) return true
  for (const match of value.matchAll(CSS_URL_TOKEN_PATTERN)) {
    const inner = (match[1] ?? '').trim().replace(/^['"]|['"]$/g, '')
    if (!SAFE_CSS_FRAGMENT_URL_PATTERN.test(inner)) return true
  }
  return false
}

function scrubInlineCss(css: string): string {
  // 宿主只保留不含外部引用的内联样式；SVG 内部仅允许 url(#id) 片段引用。
  return hasUnsafeCssValue(css) ? '' : css
}

/** 图表（宿主内联或隔离 srcdoc）共用的属性清洗：内联样式与 marker/clip/mask/fill/stroke 引用。 */
function scrubDiagramContainer(container: Element): void {
  for (const el of Array.from(container.querySelectorAll('[style]'))) {
    const cleaned = scrubInlineCss(el.getAttribute('style') ?? '')
    if (cleaned) el.setAttribute('style', cleaned)
    else el.removeAttribute('style')
  }
  for (const attrName of ['marker-start', 'marker-mid', 'marker-end', 'clip-path', 'mask', 'fill', 'stroke']) {
    for (const el of Array.from(container.querySelectorAll(`[${attrName}]`))) {
      if (hasUnsafeCssValue(el.getAttribute(attrName) ?? '')) {
        el.removeAttribute(attrName)
      }
    }
  }
}

function scrubLinks(root: Element): void {
  for (const anchor of Array.from(root.querySelectorAll('a'))) {
    const href = anchor.getAttribute('href') ?? ''
    let valid = false
    try {
      const parsed = new URL(href)
      valid = parsed.protocol === 'https:'
    } catch {
      valid = false
    }
    if (valid) {
      anchor.setAttribute('rel', 'noopener noreferrer')
      anchor.setAttribute('target', '_blank')
    } else {
      anchor.removeAttribute('href')
      anchor.removeAttribute('rel')
      anchor.removeAttribute('target')
    }
  }
}

export function safeViewerMediaUrl(url: string): string {
  const trimmed = url.trim()
  if (!trimmed) return ''
  if ((trimmed.startsWith('/v1/') || trimmed.startsWith('/share/')) && !trimmed.startsWith('//')) {
    return trimmed
  }
  if (/^(?:cairn-asset:\/\/localhost\/|cairn-asset:\/\/ws\/|http:\/\/cairn-asset\.localhost\/)/i.test(trimmed)) {
    return trimmed
  }
  if (SAFE_DATA_IMAGE_PATTERN.test(trimmed)) return trimmed
  try {
    const parsed = new URL(trimmed)
    if (parsed.protocol === 'https:' || parsed.protocol === 'blob:') return trimmed
  } catch {
    return ''
  }
  return ''
}

export function sanitizeViewerHtml(html: string, kind: PreviewContentKind): string {
  if (!html || kind === 'image') return ''
  if (kind === 'table') {
    return sanitizeHtmlWithDom(html, {
      allowedTags: TABLE_ALLOWED_TAGS,
      allowedAttributes: TABLE_ALLOWED_ATTR,
      forbidTags: ['script', 'style', 'iframe', 'object', 'embed', 'svg', 'form', 'input', 'textarea', 'select', 'button'],
      allowAria: true,
      onPostProcess: scrubLinks
    })
  }

  return sanitizeHtmlWithDom(html, {
    allowedTags: DIAGRAM_ALLOWED_TAGS,
    allowedAttributes: DIAGRAM_ALLOWED_ATTR,
    forbidTags: DIAGRAM_FORBID_TAGS,
    allowAria: true,
    useSvgProfile: true,
    scrubStyleElement: scrubInlineCss,
    onPostProcess: scrubDiagramContainer
  })
}

/**
 * 全屏图表使用零出网 `<iframe sandbox="">` 承载，SVG 内嵌样式表只在该隔离文档内生效：
 * 宿主 DOM 永远拿不到 `<style>`，图内节点/箭头/主题却保持 Mermaid 原样。
 * CSP 关闭脚本、网络与导航；样式仍经过与内联样式相同的危险构造清洗。
 */
export const DIAGRAM_SRCDOC_CSP =
  "default-src 'none'; style-src 'unsafe-inline'; img-src data:; media-src data:; " +
  "font-src data:; connect-src 'none'; frame-src 'none'; object-src 'none'; " +
  "form-action 'none'; base-uri 'none';"

const DIAGRAM_SRCDOC_SHELL_STYLE =
  'html,body{margin:0;padding:0;background:transparent;overflow:hidden;}' +
  'svg{display:block;width:100%;height:100%;max-width:none!important;}' +
  'foreignObject,foreignObject div,foreignObject p{margin:0;overflow-wrap:normal;word-break:normal;}'

export function sanitizeDiagramSvgForSrcdoc(html: string): string {
  if (!html) return ''
  return sanitizeHtmlWithDom(html, {
    allowedTags: DIAGRAM_SRCDOC_ALLOWED_TAGS,
    allowedAttributes: DIAGRAM_ALLOWED_ATTR,
    forbidTags: DIAGRAM_FORBID_TAGS,
    allowAria: true,
    useSvgProfile: true,
    scrubStyleElement: scrubInlineCss,
    onPostProcess: scrubDiagramContainer
  })
}

export function buildViewerDiagramSrcdoc(html: string): string {
  const svg = sanitizeDiagramSvgForSrcdoc(html)
  if (!svg.trim()) return ''
  // 只承载真正的图表标记；净化后没有 <svg> 的载荷不生成 srcdoc。
  try {
    if (!new DOMParser().parseFromString(svg, 'text/html').querySelector('svg')) return ''
  } catch {
    return ''
  }
  return '<!doctype html><html><head><meta charset="utf-8">' +
    `<meta http-equiv="Content-Security-Policy" content="${DIAGRAM_SRCDOC_CSP}">` +
    `<style>${DIAGRAM_SRCDOC_SHELL_STYLE}</style></head><body>${svg}</body></html>`
}
