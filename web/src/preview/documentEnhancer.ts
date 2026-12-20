/**
 * 文档预览增强（桌面与手机共用）。
 *
 * 在“同源 + sandbox="allow-same-origin"”的预览 iframe 加载完成后调用：
 * - 注入窄屏宽内容样式（表格 / 代码块 / 图片 / Mermaid）与全屏入口样式；
 * - 为横向溢出的表格与代码块插入可访问提示；
 * - 把 Mermaid SVG、正文图片、表格统一包成 `.preview-zoomable`，并挂一个
 *   “全屏查看图表 / 图片 / 表格”按钮，点击后通过 `onOpenContent` 交给
 *   `PreviewContentViewer` 展示。
 *
 * 约定与边界：
 * - 不向 iframe 添加 allow-scripts，也不改动 Mermaid 的 strict 安全策略；
 * - 只操作同源文档，跨域或文档未就绪时静默返回，不抛异常；
 * - 幂等：同一 iframe / 同一文档重复调用不会重复注入样式、重复绑定观察器或重复包裹内容；
 * - 预览内容全部来自服务端已清洗的 HTML，这里只读取和移动节点，不执行脚本。
 */

import { resolveLayoutLevel } from '../mobile/layout'

export type PreviewContentKind = 'diagram' | 'image' | 'table'

export interface PreviewContentPayload {
  kind: PreviewContentKind
  /** diagram：SVG 序列化结果；table：表格 HTML；image：空串。 */
  html: string
  /** diagram：Mermaid 源码；image：图片地址；table：空串。 */
  source: string
  /** image：替代文本，其余为空串。 */
  alt: string
}

export interface PreviewEnhanceOptions {
  onOpenContent?: (payload: PreviewContentPayload) => void
}

const STYLE_ID = 'preview-enhance-style'
const COMPACT_ATTR = 'data-preview-compact'
const WIDE_HINT_CLASS = 'preview-wide-hint'
const WIDE_HINT_ATTR = 'data-preview-wide-hint'
const WRAP_CLASS = 'preview-zoomable'
const WRAP_ATTR = 'data-preview-zoomable'
const FLOAT_BUTTON_CLASS = 'preview-zoom-button preview-zoom-float'
const ROW_BUTTON_CLASS = 'preview-zoom-button preview-zoom-row-button'
const MERMAID_ID_PREFIX = 'knowledge-diagram-'
const MERMAID_CLASS_PATTERN = /(?:^|\s)(?:flowchart|flowchart-v2|sequenceDiagram|classDiagram|stateDiagram|stateDiagram-v2|erDiagram|gantt|pie|journey|gitGraph|mindmap|timeline|quadrantChart|xychart-beta|block-beta|C4Context|C4Container|C4Component|C4Dynamic|sankey-beta|packet-beta|architecture-beta|kanban|radar-beta|treemap-beta|requirementDiagram|info)(?:\s|$)/
const TABLE_HINT_TEXT = '表格可左右滑动查看完整内容'
const CODE_HINT_TEXT = '代码可左右滑动'
const LABELS: Record<PreviewContentKind, string> = {
  diagram: '全屏查看图表',
  image: '全屏查看图片',
  table: '全屏查看表格'
}

interface FrameState {
  document: Document
  options: PreviewEnhanceOptions
  observer: MutationObserver | null
  resizeCleanup: (() => void) | null
  followUpTimers: number[]
  diagramSources: WeakMap<SVGSVGElement, string>
  pendingDiagramSources: string[]
  scanQueued: boolean
}

/** Mermaid 采用动态导入，渲染完成时间不确定；观察器之外再补几次扫描兜底。 */
const FOLLOW_UP_SCAN_DELAYS = [600, 1800, 4000]

const frameStates = new WeakMap<HTMLIFrameElement, FrameState>()
const readyDocuments = new WeakSet<Document>()
const pendingOptions = new WeakMap<Document, PreviewEnhanceOptions>()

/**
 * 全屏入口按“内容类型”分两种摆法：
 * - 图片与图表用右上角浮层，不占正文高度，桌面端悬停或键盘聚焦时出现；
 * - 表格用表格上方的一行右对齐按钮，避免浮层挡住表头。
 * 移动端（宿主 compact 布局）保留既有的宽内容规则：表格、代码块横滚 + 提示文案。
 */
const PREVIEW_STYLE = `
.preview-wide-hint { display: none; }

.preview-zoomable { position: relative; }
.preview-zoomable-image { display: inline-block; max-width: 100%; line-height: 0; }
.preview-zoomable-image > img { max-width: 100%; height: auto; cursor: zoom-in; }
.preview-zoomable-diagram { display: block; margin: 12px 0 18px; }
.preview-zoomable-diagram > svg { display: block; width: 100%; max-width: 100%; height: auto; margin: 0 auto; cursor: zoom-in; }
.preview-zoomable-diagram > svg,
svg[data-mermaid-source],
svg[id^="knowledge-diagram-"] {
  font-family: Inter, "Noto Sans SC", "Microsoft YaHei", system-ui, sans-serif;
  line-height: 1.5;
  overflow-wrap: normal;
  word-break: normal;
}
.preview-zoomable-diagram > svg foreignObject,
.preview-zoomable-diagram > svg foreignObject div,
.preview-zoomable-diagram > svg foreignObject p,
svg[data-mermaid-source] foreignObject,
svg[data-mermaid-source] foreignObject div,
svg[data-mermaid-source] foreignObject p {
  margin: 0;
  overflow-wrap: normal;
  word-break: normal;
}
.preview-zoomable-table { display: block; margin: 12px 0 16px; }
.preview-zoomable-table > table { margin: 0; }

.preview-zoom-button {
  display: inline-flex; align-items: center; justify-content: center;
  width: 28px; height: 28px; padding: 0;
  border: 1px solid rgba(15, 23, 42, .12); border-radius: 7px;
  background: rgba(255, 255, 255, .88); color: #475c56;
  backdrop-filter: blur(6px);
  cursor: pointer;
  box-shadow: 0 1px 3px rgba(15, 23, 42, .10);
  transition: background-color .14s ease, border-color .14s ease, color .14s ease, opacity .14s ease, box-shadow .14s ease;
}
.preview-zoom-button svg {
  display: block; width: 14px; height: 14px;
  fill: none; stroke: currentColor; stroke-width: 1.85;
  stroke-linecap: round; stroke-linejoin: round;
  pointer-events: none;
}
.preview-zoom-button:hover {
  background: #ffffff; border-color: #93b5ab; color: #0b5f58;
  box-shadow: 0 2px 6px rgba(15, 23, 42, .14);
}
.preview-zoom-button:focus-visible { outline: 2px solid #0b6b5f; outline-offset: 2px; opacity: 1; }

.preview-zoom-float {
  position: absolute; top: 8px; right: 8px; z-index: 3;
  opacity: 0;
}
.preview-zoomable:hover > .preview-zoom-float,
.preview-zoomable:focus-within > .preview-zoom-float { opacity: 1; }
@media (hover: none) { .preview-zoom-float { opacity: .92; } }

.preview-zoom-row {
  display: flex; align-items: center; justify-content: flex-end;
  gap: 6px; margin: 0 0 6px;
}
.preview-zoom-row-button {
  width: 26px; height: 26px;
  background: rgba(248, 250, 252, .92);
  box-shadow: none;
}
.preview-zoom-row-button:hover {
  background: #eaf3ee; border-color: #93b5ab; color: #0b5f58;
  box-shadow: none;
}

.knowledge-preview .katex-display { max-width: 100%; overflow-x: auto; overflow-y: hidden; padding: 6px 0 12px; margin: 0.9em 0; }
.knowledge-preview .knowledge-math-block { max-width: 100%; overflow-x: auto; overflow-y: hidden; margin: 12px 0; }

.preview-diagram-failed,
.preview-math-failed {
  margin: 6px 0 14px; padding: 8px 10px;
  border-left: 3px solid #bf6b1d; border-radius: 4px;
  background: #fdf5e9; color: #7a4413;
  font-size: 12px; line-height: 1.6;
}
span.preview-math-failed { display: inline-block; margin: 0 4px; padding: 1px 6px; }

html.theme-dark .preview-zoom-button { border-color: rgba(240, 246, 252, .14); background: rgba(22, 27, 34, .86); color: #9cb3ab; }
html.theme-dark .preview-zoom-button:hover { background: #1c2430; border-color: #46515e; color: #7ee787; }
html.theme-dark .preview-zoom-row-button { background: rgba(22, 27, 34, .78); }
html.theme-dark .preview-zoom-row-button:hover { background: #1c2430; }
html.theme-dark .preview-diagram-failed,
html.theme-dark .preview-math-failed { border-left-color: #d29922; background: #2b2317; color: #e3b341; }
@media (prefers-color-scheme: dark) {
  html.theme-system .preview-zoom-button { border-color: rgba(240, 246, 252, .14); background: rgba(22, 27, 34, .86); color: #9cb3ab; }
  html.theme-system .preview-zoom-button:hover { background: #1c2430; border-color: #46515e; color: #7ee787; }
  html.theme-system .preview-zoom-row-button { background: rgba(22, 27, 34, .78); }
  html.theme-system .preview-zoom-row-button:hover { background: #1c2430; }
  html.theme-system .preview-diagram-failed,
  html.theme-system .preview-math-failed { border-left-color: #d29922; background: #2b2317; color: #e3b341; }
}

.knowledge-preview .katex svg { max-width: none; height: inherit; }

/* 仅在宿主处于 compact 移动端布局时启用 16px 正文与触控友好样式，避免桌面端窄分栏 iframe 误触发。 */
html[data-preview-compact="true"] .knowledge-preview { padding-left: 16px; padding-right: 16px; }
html[data-preview-compact="true"] .knowledge-preview.markdown-body { font-size: 16px; line-height: 1.7; }
html[data-preview-compact="true"] .knowledge-preview table { display: block; max-width: 100%; overflow-x: auto; -webkit-overflow-scrolling: touch; }
html[data-preview-compact="true"] .knowledge-preview table th,
html[data-preview-compact="true"] .knowledge-preview table td { white-space: normal; overflow-wrap: anywhere; word-break: break-word; }
html[data-preview-compact="true"] .knowledge-preview pre { max-width: 100%; overflow-x: auto; -webkit-overflow-scrolling: touch; }
html[data-preview-compact="true"] .knowledge-preview pre code { overflow-x: auto; }
html[data-preview-compact="true"] .knowledge-preview img { max-width: 100%; height: auto; }
html[data-preview-compact="true"] .knowledge-preview svg { max-width: 100%; height: auto; }
html[data-preview-compact="true"] .knowledge-preview .preview-zoom-button { width: 34px; height: 34px; }
html[data-preview-compact="true"] .knowledge-preview .preview-zoom-button svg { width: 16px; height: 16px; }
html[data-preview-compact="true"] .knowledge-preview .preview-wide-hint { display: block; margin: 4px 0 6px; color: #596a65; font-size: 12px; line-height: 1.5; }
html.theme-dark .knowledge-preview .preview-wide-hint { color: #8b949e; }
@media (prefers-color-scheme: dark) {
  html.theme-system .knowledge-preview .preview-wide-hint { color: #8b949e; }
}
`

/**
 * 增强同源预览 iframe：注入宽内容样式、可访问提示与图表 / 图片 / 表格的全屏入口。
 * 重复调用安全；跨域、文档未就绪或任何意外异常都不会抛给调用方。
 */
export function enhancePreviewDocument(frame: HTMLIFrameElement, options: PreviewEnhanceOptions = {}): void {
  try {
    const doc = readFrameDocument(frame)
    if (!doc) return
    if (!doc.body) {
      waitForDocument(frame, doc, options)
      return
    }
    const state = ensureFrameState(frame, doc, options)
    scheduleScan(state)
  } catch {
    /* 预览增强失败不应影响文档阅读 */
  }
}

function readFrameDocument(frame: HTMLIFrameElement): Document | null {
  try {
    return frame.contentDocument ?? frame.contentWindow?.document ?? null
  } catch {
    // 跨域访问 contentDocument 会抛 SecurityError。
    return null
  }
}

function waitForDocument(frame: HTMLIFrameElement, doc: Document, options: PreviewEnhanceOptions): void {
  pendingOptions.set(doc, options)
  if (readyDocuments.has(doc)) return
  readyDocuments.add(doc)
  try {
    doc.addEventListener('DOMContentLoaded', () => {
      readyDocuments.delete(doc)
      const latest = pendingOptions.get(doc) ?? options
      pendingOptions.delete(doc)
      enhancePreviewDocument(frame, latest)
    }, { once: true })
  } catch {
    readyDocuments.delete(doc)
  }
}

function isHostCompactLayout(frame: HTMLIFrameElement): boolean {
  try {
    const hostDoc = frame.ownerDocument ?? (typeof document !== 'undefined' ? document : null)
    const hostLayout = hostDoc?.documentElement?.dataset?.layout
    if (hostLayout === 'compact') return true
    if (hostLayout === 'medium' || hostLayout === 'wide') return false
    const hostWin = hostDoc?.defaultView ?? (typeof window !== 'undefined' ? window : null)
    if (!hostWin) return false
    const coarse = hostWin.matchMedia?.('(pointer: coarse)')?.matches ?? false
    return resolveLayoutLevel(hostWin.innerWidth, hostWin.innerHeight, coarse) === 'compact'
  } catch {
    return false
  }
}

function syncCompactMode(frame: HTMLIFrameElement, doc: Document): void {
  const root = doc.documentElement
  if (!root) return
  if (isHostCompactLayout(frame)) root.setAttribute(COMPACT_ATTR, 'true')
  else root.removeAttribute(COMPACT_ATTR)
}

function ensureFrameState(frame: HTMLIFrameElement, doc: Document, options: PreviewEnhanceOptions): FrameState {
  const existing = frameStates.get(frame)
  if (existing && existing.document === doc) {
    // 复用已有状态，仅刷新回调，避免重复注入与重复绑定。
    existing.options = options
    syncCompactMode(frame, doc)
    return existing
  }
  if (existing) {
    existing.observer?.disconnect()
    existing.resizeCleanup?.()
    clearFollowUpScans(existing)
  }
  const state: FrameState = {
    document: doc,
    options,
    observer: null,
    resizeCleanup: null,
    followUpTimers: [],
    diagramSources: new WeakMap(),
    pendingDiagramSources: [],
    scanQueued: false
  }
  frameStates.set(frame, state)
  injectStyle(state)
  syncCompactMode(frame, doc)
  installObserver(state)
  installResizeListener(state, frame)
  scheduleFollowUpScans(state)
  return state
}

function scheduleFollowUpScans(state: FrameState): void {
  const view = state.document.defaultView
  if (!view) return
  for (const delay of FOLLOW_UP_SCAN_DELAYS) {
    const timer = view.setTimeout(() => {
      state.followUpTimers = state.followUpTimers.filter(item => item !== timer)
      scheduleScan(state)
    }, delay)
    state.followUpTimers.push(timer)
  }
}

function clearFollowUpScans(state: FrameState): void {
  const view = state.document.defaultView
  for (const timer of state.followUpTimers) view?.clearTimeout(timer)
  state.followUpTimers = []
}

function injectStyle(state: FrameState): void {
  const doc = state.document
  if (doc.getElementById(STYLE_ID)) return
  const style = doc.createElement('style')
  style.id = STYLE_ID
  style.textContent = PREVIEW_STYLE
  const parent = doc.head ?? doc.documentElement
  parent?.append(style)
}

function scheduleScan(state: FrameState): void {
  if (state.scanQueued) return
  state.scanQueued = true
  queueMicrotask(() => {
    state.scanQueued = false
    try {
      markWideContent(state)
      wrapDiagrams(state)
      wrapImages(state)
      wrapTables(state)
    } catch {
      /* 单次扫描失败不影响后续调用 */
    }
  })
}

function markWideContent(state: FrameState): void {
  const body = state.document.body
  if (!body) return
  cleanupOrphanHints(state)
  for (const element of Array.from(body.querySelectorAll<HTMLElement>('table, pre'))) {
    try {
      const marked = element.getAttribute(WIDE_HINT_ATTR) === '1'
      if (isHorizontallyScrollable(element) && element.scrollWidth > element.clientWidth + 2) {
        if (marked && hasHintBefore(element)) continue
        removeHintBefore(element)
        insertHint(state, element)
      } else if (marked) {
        removeHintBefore(element)
        element.removeAttribute(WIDE_HINT_ATTR)
      }
    } catch {
      /* 单个容器失败不影响整篇文档 */
    }
  }
}

function cleanupOrphanHints(state: FrameState): void {
  const body = state.document.body
  if (!body) return
  for (const hint of Array.from(body.querySelectorAll('.' + WIDE_HINT_CLASS))) {
    const next = hint.nextElementSibling
    if (!next || !next.matches('table, pre') || next.getAttribute(WIDE_HINT_ATTR) !== '1') hint.remove()
  }
}

function isHorizontallyScrollable(element: HTMLElement): boolean {
  const view = element.ownerDocument.defaultView
  if (!view) return false
  try {
    const overflowX = view.getComputedStyle(element).overflowX
    return overflowX === 'auto' || overflowX === 'scroll' || overflowX === 'overlay'
  } catch {
    return false
  }
}

function hasHintBefore(element: HTMLElement): boolean {
  const previous = element.previousElementSibling
  return previous !== null && previous.classList.contains(WIDE_HINT_CLASS)
}

function removeHintBefore(element: HTMLElement): void {
  const previous = element.previousElementSibling
  if (previous !== null && previous.classList.contains(WIDE_HINT_CLASS)) previous.remove()
}

function insertHint(state: FrameState, element: HTMLElement): void {
  const parent = element.parentNode
  if (!parent) return
  const hint = state.document.createElement('p')
  hint.className = WIDE_HINT_CLASS
  hint.setAttribute('role', 'note')
  hint.textContent = element.localName === 'table' ? TABLE_HINT_TEXT : CODE_HINT_TEXT
  parent.insertBefore(hint, element)
  element.setAttribute(WIDE_HINT_ATTR, '1')
}

function wrapDiagrams(state: FrameState): void {
  const body = state.document.body
  if (!body) return
  for (const svg of Array.from(body.querySelectorAll<SVGSVGElement>('svg'))) {
    try {
      if (!isMermaidSvg(svg) || isWrapped(svg)) continue
      wrapFloating(state, svg, 'diagram')
    } catch {
      /* 单个图表失败不影响其他图表 */
    }
  }
}

function wrapImages(state: FrameState): void {
  const body = state.document.body
  if (!body) return
  for (const image of Array.from(body.querySelectorAll<HTMLImageElement>('img'))) {
    try {
      if (isWrapped(image)) continue
      wrapFloating(state, image, 'image')
    } catch {
      /* 单张图片失败不影响其他图片 */
    }
  }
}

function wrapTables(state: FrameState): void {
  const body = state.document.body
  if (!body) return
  for (const table of Array.from(body.querySelectorAll<HTMLTableElement>('table'))) {
    try {
      if (isWrapped(table) || table.closest('table') !== table) continue
      wrapTable(state, table)
    } catch {
      /* 单个表格失败不影响其他表格 */
    }
  }
}

function isMermaidSvg(svg: SVGSVGElement): boolean {
  if (svg.closest('.katex, .knowledge-math-block, .knowledge-math-inline')) return false
  if ((svg.getAttribute('id') ?? '').startsWith(MERMAID_ID_PREFIX)) return true
  if (svg.hasAttribute('data-mermaid') || svg.hasAttribute('data-mermaid-source')) return true
  if (svg.getAttribute('aria-roledescription')) return true
  if (MERMAID_CLASS_PATTERN.test(svg.getAttribute('class') ?? '')) return true
  // 预览后端会剥离用户 HTML 中的 svg，因此带 viewBox 且内嵌自身样式的 svg 只可能来自 Mermaid。
  return svg.hasAttribute('viewBox') && svg.querySelector('style') !== null
}

function isWrapped(element: Element): boolean {
  const parent = element.parentElement
  return parent !== null && parent.getAttribute(WRAP_ATTR) !== null
}

/** 图片与图表：右上角浮层按钮 + 点击内容本体直接打开。 */
function wrapFloating(state: FrameState, element: SVGSVGElement | HTMLImageElement, kind: 'diagram' | 'image'): void {
  const doc = state.document
  const parent = element.parentElement
  if (!parent) return
  const wrapper = doc.createElement(kind === 'image' ? 'span' : 'div')
  wrapper.className = `${WRAP_CLASS} preview-zoomable-${kind}`
  wrapper.setAttribute(WRAP_ATTR, kind)
  parent.insertBefore(wrapper, element)
  wrapper.append(element)
  const button = createButton(state, kind, FLOAT_BUTTON_CLASS)
  wrapper.append(button)
  const open = () => openContent(state, element, kind)
  button.addEventListener('click', open)
  element.addEventListener('click', event => {
    // 图片可能被外链包住，链到外站的场景保留链接行为。
    if ((event.target as Element | null)?.closest('a[href]')) return
    event.preventDefault()
    open()
  })
}

/** 表格：整屏看表需要横向空间，按钮放在表格上方一行，避免浮层压住表头。 */
function wrapTable(state: FrameState, table: HTMLTableElement): void {
  const doc = state.document
  const parent = table.parentElement
  if (!parent) return
  const wrapper = doc.createElement('div')
  wrapper.className = `${WRAP_CLASS} preview-zoomable-table`
  wrapper.setAttribute(WRAP_ATTR, 'table')
  parent.insertBefore(wrapper, table)
  const row = doc.createElement('div')
  row.className = 'preview-zoom-row'
  const button = createButton(state, 'table', ROW_BUTTON_CLASS)
  button.addEventListener('click', () => openContent(state, table, 'table'))
  row.append(button)
  wrapper.append(row)
  wrapper.append(table)
}

const SVG_NS = 'http://www.w3.org/2000/svg'

function createButton(state: FrameState, kind: PreviewContentKind, className: string): HTMLButtonElement {
  const doc = state.document
  const button = doc.createElement('button')
  const label = LABELS[kind]
  button.type = 'button'
  button.className = className
  button.setAttribute('aria-label', label)
  button.title = label
  button.setAttribute('aria-haspopup', 'dialog')

  const svg = doc.createElementNS(SVG_NS, 'svg')
  svg.setAttribute('viewBox', '0 0 24 24')
  svg.setAttribute('aria-hidden', 'true')
  const path = doc.createElementNS(SVG_NS, 'path')
  path.setAttribute('d', 'M4 9V4h5m6 0h5v5M4 15v5h5m6 0h5v-5')
  svg.append(path)
  button.append(svg)
  return button
}

function openContent(state: FrameState, element: Element, kind: PreviewContentKind): void {
  let payload: PreviewContentPayload
  try {
    payload = buildPayload(state, element, kind)
  } catch {
    return
  }
  try {
    state.options.onOpenContent?.(payload)
  } catch {
    /* 回调异常不得影响预览 */
  }
}

function buildPayload(state: FrameState, element: Element, kind: PreviewContentKind): PreviewContentPayload {
  if (kind === 'image') {
    const image = element as HTMLImageElement
    return { kind, html: '', source: image.currentSrc || image.src, alt: image.alt ?? '' }
  }
  if (kind === 'table') {
    return { kind, html: element.outerHTML, source: '', alt: '' }
  }
  const svg = element as SVGSVGElement
  return { kind, html: svg.outerHTML, source: diagramSource(state, svg), alt: '' }
}

function diagramSource(state: FrameState, svg: SVGSVGElement): string {
  const explicit = svg.getAttribute('data-mermaid-source')
  if (explicit) return explicit
  const stored = state.diagramSources.get(svg)
  if (stored !== undefined) return stored
  const pending = state.pendingDiagramSources.shift()
  if (pending !== undefined) {
    state.diagramSources.set(svg, pending)
    return pending
  }
  // renderMermaid 成功后源码块已被替换；失败时源码仍以 pre.mermaid 形式保留，
  // 这里只兜底读取紧邻的 pre，取不到就传空串。
  const previous = svg.previousElementSibling
  if (previous !== null && previous.localName === 'pre') return previous.textContent ?? ''
  const next = svg.nextElementSibling
  if (next !== null && next.localName === 'pre') return next.textContent ?? ''
  return ''
}

function installObserver(state: FrameState): void {
  const body = state.document.body
  if (!body || typeof MutationObserver === 'undefined') return
  try {
    const observer = new MutationObserver(mutations => {
      let shouldScan = false
      for (const mutation of mutations) {
        if (mutation.type !== 'childList') continue
        shouldScan = true
        const removedSources: string[] = []
        for (const node of Array.from(mutation.removedNodes)) {
          const source = readMermaidSourceBlock(node)
          if (source !== null) removedSources.push(source)
        }
        for (const node of Array.from(mutation.addedNodes)) {
          if (node.nodeType !== 1 || (node as Element).localName !== 'svg') continue
          const svg = node as SVGSVGElement
          const source = removedSources.length > 0 ? removedSources.shift() : state.pendingDiagramSources.shift()
          if (source !== undefined) state.diagramSources.set(svg, source)
        }
        // 同一记录中未配对到 svg 的源码留给后续添加的 svg。
        state.pendingDiagramSources.push(...removedSources)
      }
      if (shouldScan) scheduleScan(state)
    })
    observer.observe(body, { childList: true, subtree: true })
    state.observer = observer
  } catch {
    /* 观察器不可用时仍保留首次扫描结果 */
  }
}

function readMermaidSourceBlock(node: Node): string | null {
  if (node.nodeType !== 1) return null
  const element = node as Element
  if (element.localName !== 'pre') return null
  const hasMermaidMarker = element.classList.contains('mermaid')
    || element.querySelector('code.language-mermaid') !== null
  return hasMermaidMarker ? element.textContent ?? '' : null
}

function installResizeListener(state: FrameState, frame: HTMLIFrameElement): void {
  const view = state.document.defaultView
  const cleanups: Array<() => void> = []

  if (view) {
    let timer: number | undefined
    const onResize = () => {
      if (timer !== undefined) view.clearTimeout(timer)
      timer = view.setTimeout(() => {
        timer = undefined
        syncCompactMode(frame, state.document)
        scheduleScan(state)
      }, 150)
    }
    try {
      view.addEventListener('resize', onResize, { passive: true })
      cleanups.push(() => {
        if (timer !== undefined) view.clearTimeout(timer)
        view.removeEventListener('resize', onResize)
      })
    } catch {
      /* 无法监听预览视口时继续尝试监听宿主布局 */
    }
  }

  const onHostLayoutChange = () => {
    syncCompactMode(frame, state.document)
    scheduleScan(state)
  }

  try {
    const hostDoc = frame.ownerDocument ?? (typeof document !== 'undefined' ? document : null)
    const hostWin = hostDoc?.defaultView ?? (typeof window !== 'undefined' ? window : null)
    if (hostWin && hostWin !== view) {
      hostWin.addEventListener('resize', onHostLayoutChange, { passive: true })
      cleanups.push(() => hostWin.removeEventListener('resize', onHostLayoutChange))
    }
    const hostRoot = hostDoc?.documentElement
    if (hostRoot && typeof MutationObserver !== 'undefined') {
      const hostObserver = new MutationObserver(onHostLayoutChange)
      hostObserver.observe(hostRoot, { attributes: true, attributeFilter: ['data-layout'] })
      cleanups.push(() => hostObserver.disconnect())
    }
  } catch {
    /* 宿主布局监听不可用时保留初始判定 */
  }

  if (cleanups.length > 0) {
    state.resizeCleanup = () => {
      for (const cleanup of cleanups) cleanup()
    }
  }
}
