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

import PREVIEW_STYLE from './documentEnhancer.css?raw'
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

/** 移除 iframe 不一定会派发 pagehide。宿主主动释放会引用旧文档的全局监听器。 */
export function releasePreviewDocument(frame: HTMLIFrameElement | null) {
  if (!frame) return
  const state = frameStates.get(frame)
  if (!state) return
  frameStates.delete(frame)
  state.options = {}
  state.observer?.disconnect()
  state.resizeCleanup?.()
  clearFollowUpScans(state)
}

function ensureFrameState(frame: HTMLIFrameElement, doc: Document, options: PreviewEnhanceOptions): FrameState {
  const existing = frameStates.get(frame)
  if (existing && existing.document === doc) {
    // 复用已有状态，仅刷新回调，避免重复注入与重复绑定。
    existing.options = options
    syncCompactMode(frame, doc)
    return existing
  }
  if (existing) releasePreviewDocument(frame)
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
      wrapDiagrams(state)
      wrapImages(state)
      wrapTables(state)
      markWideContent(state)
    } catch {
      /* 单次扫描失败不影响后续调用 */
    }
  })
}

function markWideContent(state: FrameState): void {
  const body = state.document.body
  if (!body) return
  cleanupOrphanHints(state)
  for (const element of Array.from(body.querySelectorAll<HTMLElement>('.preview-table-scroll, table, pre'))) {
    try {
      if (element.localName === 'table' && element.parentElement?.classList.contains('preview-table-scroll')) continue
      const isTableTarget = element.localName === 'table' || element.classList.contains('preview-table-scroll')
      const hintAnchor = isTableTarget ? (element.closest('.preview-zoomable-table') ?? element) : element
      const marked = element.getAttribute(WIDE_HINT_ATTR) === '1'
      if (isHorizontallyScrollable(element) && element.scrollWidth > element.clientWidth + 2) {
        if (marked && hasWideHint(element, hintAnchor)) continue
        removeWideHint(element, hintAnchor)
        insertHint(state, element, hintAnchor, isTableTarget)
      } else if (marked) {
        removeWideHint(element, hintAnchor)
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
    const row = hint.closest('.preview-zoom-row')
    if (row) {
      const scroller = row.nextElementSibling
      if (!scroller || !scroller.classList.contains('preview-table-scroll') || scroller.getAttribute(WIDE_HINT_ATTR) !== '1') hint.remove()
      continue
    }
    const next = hint.nextElementSibling
    if (!next || !next.matches('.preview-table-scroll, table, pre') || next.getAttribute(WIDE_HINT_ATTR) !== '1') hint.remove()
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

function hasWideHint(element: HTMLElement, hintAnchor: Element): boolean {
  const row = hintAnchor.classList.contains('preview-zoomable-table')
    ? hintAnchor.querySelector(':scope > .preview-zoom-row')
    : null
  if (row) return row.querySelector('.' + WIDE_HINT_CLASS) !== null
  const previous = element.previousElementSibling
  return previous !== null && previous.classList.contains(WIDE_HINT_CLASS)
}

function removeWideHint(element: HTMLElement, hintAnchor: Element): void {
  const row = hintAnchor.classList.contains('preview-zoomable-table')
    ? hintAnchor.querySelector(':scope > .preview-zoom-row')
    : null
  if (row) row.querySelector('.' + WIDE_HINT_CLASS)?.remove()
  const previous = element.previousElementSibling
  if (previous !== null && previous.classList.contains(WIDE_HINT_CLASS)) previous.remove()
}

function insertHint(state: FrameState, element: HTMLElement, hintAnchor: Element, isTableTarget: boolean): void {
  const hint = state.document.createElement('p')
  hint.className = WIDE_HINT_CLASS
  hint.setAttribute('role', 'note')
  hint.textContent = isTableTarget ? TABLE_HINT_TEXT : CODE_HINT_TEXT
  const row = hintAnchor.classList.contains('preview-zoomable-table')
    ? hintAnchor.querySelector(':scope > .preview-zoom-row')
    : null
  if (row) {
    row.prepend(hint)
  } else {
    const parent = element.parentNode
    if (!parent) return
    parent.insertBefore(hint, element)
  }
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
      if (isWrapped(table) || table.parentElement?.classList.contains('preview-table-scroll') || table.closest('table') !== table) continue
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

/** 表格：按钮与宽表提示位于横向滚动容器上方一行，避免浮层压住表头或随表格滚走。 */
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
  const scroller = doc.createElement('div')
  scroller.className = 'preview-table-scroll'
  scroller.append(table)
  wrapper.append(row)
  wrapper.append(scroller)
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
  path.setAttribute('d', 'M3 9V4h5m8 0h5v5M3 15v5h5m8 0h5v-5')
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
