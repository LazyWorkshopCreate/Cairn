import DOMPurify from 'dompurify'

export interface DomSanitizeOptions {
  allowedTags: ReadonlySet<string>
  allowedAttributes: ReadonlySet<string>
  forbidTags: readonly string[]
  allowAria?: boolean
  useSvgProfile?: boolean
  scrubStyleElement?: (css: string) => string
  onPostProcess?: (container: Element) => void
}

const HARD_BLOCKED_TAGS = new Set([
  'script', 'iframe', 'object', 'embed', 'form', 'input', 'textarea',
  'select', 'button', 'link', 'meta', 'base', 'frame', 'frameset'
])

/**
 * SVG <foreignObject> 内部只放行纯文本排版 HTML 标签，禁止嵌套 <style>/<svg>/<math>/<foreignObject>，
 * 配合 DOMPurify 的 HTML_INTEGRATION_POINTS: { foreignobject: true } 在保留 Mermaid 标签文字的同时杜绝 mXSS。
 */
const FOREIGN_OBJECT_ALLOWED_TAGS = new Set([
  'div', 'span', 'p', 'br', 'b', 'strong', 'i', 'em', 'code', 'ul', 'ol', 'li'
])

export function buildDomPurifyConfig(options: DomSanitizeOptions): Parameters<typeof DOMPurify.sanitize>[1] {
  if (options.useSvgProfile) {
    return {
      USE_PROFILES: { svg: true, svgFilters: true, html: true },
      ADD_TAGS: ['foreignObject', 'style'],
      HTML_INTEGRATION_POINTS: { foreignobject: true },
      ADD_ATTR: [
        'xmlns', 'viewBox', 'preserveAspectRatio', 'markerWidth', 'markerHeight',
        'markerUnits', 'refX', 'refY', 'orient', 'dominant-baseline', 'text-anchor',
        'aria-roledescription'
      ],
      FORBID_TAGS: [...options.forbidTags],
      FORBID_CONTENTS: [...options.forbidTags],
      ALLOW_DATA_ATTR: false,
      ALLOW_ARIA_ATTR: Boolean(options.allowAria),
      ALLOW_UNKNOWN_PROTOCOLS: false
    }
  }
  return {
    ALLOWED_TAGS: [...options.allowedTags, 'div'],
    ALLOWED_ATTR: [...options.allowedAttributes],
    ALLOW_DATA_ATTR: false,
    ALLOW_ARIA_ATTR: Boolean(options.allowAria),
    ALLOW_UNKNOWN_PROTOCOLS: false,
    FORBID_TAGS: [...options.forbidTags],
    FORBID_CONTENTS: [...options.forbidTags]
  }
}

function isAllowedAttribute(
  attr: Attr,
  allowedAttributes: ReadonlySet<string>,
  allowAria: boolean
): boolean {
  const name = attr.name.toLowerCase()
  if (name.startsWith('on')) return false
  if (name.startsWith('data-')) return false
  if (name === 'srcdoc') return false
  if (allowAria && name.startsWith('aria-')) return true
  return allowedAttributes.has(name)
}

function pruneElementTree(
  parent: Element,
  allowedTags: ReadonlySet<string>,
  allowedAttributes: ReadonlySet<string>,
  allowAria: boolean,
  scrubStyleElement?: (css: string) => string,
  insideForeignObject = false,
  parentTag = ''
): void {
  for (const child of Array.from(parent.childNodes)) {
    if (child.nodeType === 8) {
      // 剥离 HTML 注释，避免条件注释或解析差异逃逸。
      child.parentNode?.removeChild(child)
      continue
    }
    if (child.nodeType !== 1) continue
    const el = child as Element
    const tag = el.localName.toLowerCase()
    if (HARD_BLOCKED_TAGS.has(tag) || !allowedTags.has(tag)) {
      el.remove()
      continue
    }
    if (insideForeignObject && !FOREIGN_OBJECT_ALLOWED_TAGS.has(tag)) {
      el.remove()
      continue
    }
    if (tag === 'style' && parentTag !== 'svg') {
      el.remove()
      continue
    }
    for (const attr of Array.from(el.attributes)) {
      if (!isAllowedAttribute(attr, allowedAttributes, allowAria)) {
        el.removeAttribute(attr.name)
      }
    }
    if (tag === 'style' && scrubStyleElement) {
      const cleanedCss = scrubStyleElement(el.textContent ?? '')
      if (cleanedCss) el.textContent = cleanedCss
      else {
        el.remove()
        continue
      }
    }
    pruneElementTree(
      el,
      allowedTags,
      allowedAttributes,
      allowAria,
      scrubStyleElement,
      insideForeignObject || tag === 'foreignobject',
      tag
    )
  }
}

function parseDomContainer(
  parser: DOMParser,
  markup: string,
  allowSvgXmlFallback: boolean
): Element {
  if (allowSvgXmlFallback) {
    const trimmed = markup.trim()
    if (trimmed.toLowerCase().startsWith('<svg')) {
      const svgDoc = parser.parseFromString(trimmed, 'image/svg+xml')
      if (!svgDoc.querySelector('parsererror') && svgDoc.documentElement) {
        const wrapper = svgDoc.createElement('div')
        wrapper.appendChild(svgDoc.documentElement)
        return wrapper
      }
    }
  }
  const doc = parser.parseFromString(`<!doctype html><body>${markup}</body>`, 'text/html')
  return doc.body
}

export function sanitizeHtmlWithDom(rawHtml: string, options: DomSanitizeOptions): string {
  const parser = new DOMParser()
  const isHappyDom =
    typeof window !== 'undefined' &&
    'happyDOM' in (window as unknown as Record<string, unknown>)
  const useSvgXml = Boolean(options.useSvgProfile && isHappyDom)

  // 阶段 1：用惰性 DOMParser 先做一遍严格标签/事件剪枝，确保不触发脚本也不依赖单一实现。
  const preContainer = parseDomContainer(parser, rawHtml, useSvgXml)
  pruneElementTree(
    preContainer,
    options.allowedTags,
    options.allowedAttributes,
    Boolean(options.allowAria),
    options.scrubStyleElement
  )

  // 阶段 2：在浏览器 WebView 下启用 DOMPurify 全量 mXSS / DOM-clobbering 防护；
  // happy-dom 17 对 <svg>/<foreignObject>/<style> 的 HTML 解析存在已知缺陷，因此测试态对 SVG 使用 XML DOMParser + 前后双轮白名单剪枝。
  const purified = useSvgXml
    ? `<div>${preContainer.innerHTML}</div>`
    : DOMPurify.sanitize(`<div>${preContainer.innerHTML}</div>`, buildDomPurifyConfig(options))

  // 阶段 3：在惰性 DOM 树上再次校验结构并改写 URL，绝不用正则拼装 HTML。
  const postMarkup = useSvgXml ? preContainer.innerHTML : purified
  const postRoot = parseDomContainer(parser, postMarkup, useSvgXml)
  const container =
    !useSvgXml &&
    postRoot.firstElementChild?.localName === 'div' &&
    postRoot.children.length === 1
      ? postRoot.firstElementChild
      : postRoot
  pruneElementTree(
    container,
    options.allowedTags,
    options.allowedAttributes,
    Boolean(options.allowAria),
    options.scrubStyleElement
  )
  options.onPostProcess?.(container)
  return container.innerHTML
}
