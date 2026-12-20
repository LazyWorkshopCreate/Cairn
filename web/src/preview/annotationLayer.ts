import type { AnchorRequest, DiscussionThread } from '../discussions'
import { anchorStateLabel, normalizeAnchorState } from '../discussions'

/**
 * 宿主侧批注层（ADR-0003 A2/A16）。
 *
 * - 预览 iframe 禁脚本，所有监听与绘制都由父页面经同源 contentDocument 完成；
 * - 绝不向预览文档注入 <script>，不放宽 sandbox / CSP；
 * - 高亮按能力检测渐进增强：CSS Custom Highlight API → 宿主侧 overlay → <mark>（需显式启用）；
 * - 不只靠颜色传达状态：在预览文档内注入可聚焦的无障碍列表，讨论侧栏另给引文与状态文案。
 *
 * 已知边界：前端 NFC 按单个 code point 处理，跨 code point 的组合字符序列可能与服务端
 * kb-nt-v1 投影不一致；此时服务端以 422 anchor_mismatch 拒绝，不会污染锚点数据。
 */
export type HighlightMode = 'css-highlight' | 'overlay' | 'mark' | 'none'

export interface ClientRectLike {
  left: number
  top: number
  right: number
  bottom: number
  width: number
  height: number
}

export interface AnnotationSelection {
  anchor: AnchorRequest
  quote: string
  rect?: ClientRectLike
}

export interface AnnotationHoverEvent {
  thread: DiscussionThread
  threadId: string
  rect: ClientRectLike
}

export interface AnnotationLayerOptions {
  onSelection?: (selection: AnnotationSelection) => void
  onSelectionClear?: () => void
  onQuickComment?: () => void
  onHighlightClick?: (threadId: string) => void
  onHighlightHover?: (event: AnnotationHoverEvent | null) => void
  /** 三级降级会改变预览 DOM，默认关闭；启用前须单独评审（A16）。 */
  forceMode?: HighlightMode
  maxQuoteLength?: number
  contextLength?: number
}

export interface AnnotationLayer {
  mode: HighlightMode
  setThreads(threads: DiscussionThread[]): void
  scrollToThread(threadId: string): boolean
  refresh(): void
  detach(): void
}

interface TextSpan { node: Text; start: number; end: number }
interface BlockIndex {
  element: Element
  key: string
  start: number
  text: string
  origins: number[]
  ends: number[]
  nodes: TextSpan[]
}
interface DocumentIndex { blocks: BlockIndex[] }
interface Located { thread: DiscussionThread; threadId: string; range: Range; quote: string; label: string }

const STYLE_ID = 'kb-annotation-style'
const A11Y_ID = 'kb-annotation-a11y'
const OVERLAY_CLASS = 'kb-annotation-overlay'
const ACTIVE_HIGHLIGHT = 'kb-annotation-active'
const HOVER_HIGHLIGHT = 'kb-annotation-hover'

/** 与服务端 NormalizeFragment 对齐：CRLF→LF、空白折叠、NFC，并保留到原始文本的起止偏移映射。 */
export function normalizeWithRanges(raw: string): { text: string; origins: number[]; ends: number[] } {
  const origins: number[] = []
  const ends: number[] = []
  let text = ''
  let pendingSpaceStart = -1
  let pendingSpaceEnd = -1
  let i = 0
  while (i < raw.length) {
    const codePoint = String.fromCodePoint(raw.codePointAt(i) as number)
    const width = codePoint.length
    if (codePoint === '\r' || codePoint === '\n' || /\s/u.test(codePoint)) {
      if (text.length > 0) {
        if (pendingSpaceStart < 0) pendingSpaceStart = i
        pendingSpaceEnd = codePoint === '\r' && raw[i + 1] === '\n' ? i + 2 : i + width
      }
      if (codePoint === '\r' && raw[i + 1] === '\n') i += 1
      i += width
      continue
    }
    if (pendingSpaceStart >= 0) {
      text += ' '
      origins.push(pendingSpaceStart)
      ends.push(pendingSpaceEnd)
      pendingSpaceStart = -1
      pendingSpaceEnd = -1
    }
    const normalized = codePoint.normalize('NFC')
    text += normalized
    for (let k = 0; k < normalized.length; k++) {
      origins.push(i)
      ends.push(i + width)
    }
    i += width
  }
  return { text, origins, ends }
}

/** 与服务端 NormalizeFragment 对齐：CRLF→LF、空白折叠、NFC，并保留到原始文本的偏移映射。 */
export function normalizeWithMap(raw: string): { text: string; origins: number[] } {
  const { text, origins } = normalizeWithRanges(raw)
  return { text, origins }
}

export function detectHighlightMode(): HighlightMode {
  const scope = globalThis as unknown as { CSS?: { highlights?: unknown }; Highlight?: unknown }
  if (scope.CSS?.highlights && typeof scope.Highlight === 'function') return 'css-highlight'
  return 'overlay'
}

function blockNumber(element: Element): number {
  const value = element.getAttribute('data-kb-block') ?? ''
  return Number.parseInt(value.replace(/^b/, ''), 10) || 0
}

function injectedAncestor(node: Node, root: Element): boolean {
  let parent = node.parentElement
  while (parent && parent !== root) {
    const classes = typeof parent.className === 'string'
      ? parent.className.split(/\s+/)
      : Array.from(parent.classList ?? [])
    if (classes.some(item => item.startsWith('knowledge-') || item.startsWith('kb-')
      || item === 'math' || item === 'katex')) return true
    parent = parent.parentElement
  }
  return false
}

function collectNodes(root: Element): { nodes: TextSpan[]; raw: string } {
  const doc = root.ownerDocument
  const walker = doc.createTreeWalker(root, NodeFilter.SHOW_TEXT)
  const nodes: TextSpan[] = []
  let cursor = 0
  let current = walker.nextNode()
  while (current) {
    if (!injectedAncestor(current, root)) {
      const text = current as Text
      nodes.push({ node: text, start: cursor, end: cursor + text.data.length })
      cursor += text.data.length
    }
    current = walker.nextNode()
  }
  return { nodes, raw: nodes.map(item => item.node.data).join('') }
}

function buildDocumentIndex(doc: Document): DocumentIndex {
  const root = doc.querySelector('article.knowledge-preview') ?? doc.body
  if (!root) return { blocks: [] }
  const elements = Array.from(root.querySelectorAll('[data-kb-block]'))
    .sort((left, right) => blockNumber(left) - blockNumber(right))
  const blocks: BlockIndex[] = []
  let position = 0
  for (const element of elements) {
    const { nodes, raw } = collectNodes(element)
    const { text, origins, ends } = normalizeWithRanges(raw)
    if (!text) continue
    if (position > 0) position += 1
    blocks.push({
      element, key: element.getAttribute('data-kb-block') ?? '',
      start: position, text, origins, ends, nodes
    })
    position += Array.from(text).length
  }
  return { blocks }
}

function codePointsToUtf16(text: string, count: number): number {
  return Array.from(text).slice(0, Math.max(0, count)).join('').length
}

function normalizedIndex(origins: number[], rawOffset: number): number {
  if (origins.length === 0) return 0
  for (let i = 0; i < origins.length; i++) if (origins[i] >= rawOffset) return i
  return origins.length
}

function rawOffset(nodes: TextSpan[], container: Node, offset: number, doc: Document,
  block: Element): number {
  if (container.nodeType === Node.TEXT_NODE) {
    const found = nodes.find(item => item.node === container)
    return found ? found.start + Math.min(offset, found.node.data.length) : -1
  }
  const probe = doc.createRange()
  probe.setStart(block, 0)
  probe.setEnd(container, offset)
  return probe.toString().length
}

function nodeAt(nodes: TextSpan[], raw: number): { node: Text; offset: number } | null {
  const found = nodes.find(item => raw >= item.start && raw <= item.end)
  if (!found) return null
  return { node: found.node, offset: Math.max(0, Math.min(found.node.data.length, raw - found.start)) }
}

/** 把选区序列化为服务端可校验的锚点；跨块、空选区、超长选区一律拒绝。 */
export function serializeSelection(doc: Document,
  options: { maxQuoteLength?: number; contextLength?: number } = {}): AnnotationSelection | null {
  const selection = doc.getSelection?.()
  if (!selection || selection.rangeCount === 0 || selection.isCollapsed) return null
  const range = selection.getRangeAt(0)
  const closest = (node: Node): Element | null => {
    const element = node.nodeType === Node.ELEMENT_NODE ? node as Element : node.parentElement
    return element?.closest('[data-kb-block]') ?? null
  }
  const startBlock = closest(range.startContainer)
  const endBlock = closest(range.endContainer)
  if (!startBlock || startBlock !== endBlock) return null
  const index = buildDocumentIndex(doc)
  const block = index.blocks.find(item => item.element === startBlock)
  if (!block) return null
  const from = rawOffset(block.nodes, range.startContainer, range.startOffset, doc, block.element)
  const to = rawOffset(block.nodes, range.endContainer, range.endOffset, doc, block.element)
  if (from < 0 || to <= from) return null
  const normStart = normalizedIndex(block.origins, from)
  const normEnd = normalizedIndex(block.origins, to)
  const exact = block.text.slice(normStart, normEnd)
  const length = Array.from(exact).length
  const max = options.maxQuoteLength ?? 512
  if (length === 0 || length > max || injectedAncestor(range.commonAncestorContainer, block.element)) return null
  const context = options.contextLength ?? 32
  const beforePoints = Array.from(block.text.slice(0, normStart))
  const afterPoints = Array.from(block.text.slice(normEnd))
  const prefix = beforePoints.slice(Math.max(0, beforePoints.length - context)).join('')
  const suffix = afterPoints.slice(0, context).join('')
  const start = block.start + beforePoints.length
  return {
    quote: exact,
    anchor: {
      kind: 'text_quote', exact, prefix, suffix,
      start, end: start + length,
      blockKey: block.key,
      coordinateUnit: 'unicode-code-point',
      normalizationProfile: 'kb-nt-v1'
    }
  }
}

const STYLE = `
::highlight(${ACTIVE_HIGHLIGHT}) {
  background-color: rgba(245, 166, 35, 0.16);
  text-decoration: underline solid #e59e1b;
  text-decoration-thickness: 2px;
  color: inherit;
}
::highlight(${HOVER_HIGHLIGHT}) {
  background-color: rgba(245, 166, 35, 0.34);
  text-decoration: underline solid #d97706;
  text-decoration-thickness: 2px;
  color: inherit;
}
.kb-annotation-mark {
  background: rgba(245, 166, 35, 0.16);
  border-bottom: 2px solid #e59e1b;
  color: inherit;
  padding: 0;
  border-radius: 2px;
  cursor: pointer;
}
.${A11Y_ID} { position: absolute; width: 1px; height: 1px; overflow: hidden; clip-path: inset(50%); white-space: nowrap; }
.${A11Y_ID}:focus-within { position: static; width: auto; height: auto; clip-path: none; padding: 8px 12px; background: #fff8e6; border-top: 1px solid #e6c86a; white-space: normal; }
.${A11Y_ID} [role="listitem"] { display: block; font-size: 12px; color: #5c4a1a; margin: 2px 0; }
.${A11Y_ID} [role="listitem"]:focus { outline: 2px solid #0b6b5f; }
`

function toViewportRect(frame: HTMLIFrameElement, box: DOMRect | ClientRectLike): ClientRectLike {
  const frameRect = frame.getBoundingClientRect?.() ?? { left: 0, top: 0 }
  return {
    left: frameRect.left + box.left,
    top: frameRect.top + box.top,
    right: frameRect.left + box.right,
    bottom: frameRect.top + box.bottom,
    width: box.width,
    height: box.height
  }
}

function selectionRect(frame: HTMLIFrameElement, doc: Document): ClientRectLike | undefined {
  const selection = doc.getSelection?.()
  if (!selection || selection.rangeCount === 0 || selection.isCollapsed) return undefined
  const range = selection.getRangeAt(0)
  const rects = Array.from(range.getClientRects?.() ?? []).filter(r => r.width > 0 || r.height > 0)
  const box = rects.length > 0 ? rects[rects.length - 1] : range.getBoundingClientRect?.()
  if (!box || (box.width === 0 && box.height === 0)) return undefined
  return toViewportRect(frame, box)
}

function applyStyle(doc: Document): void {
  if (doc.getElementById(STYLE_ID)) return
  const style = doc.createElement('style')
  style.id = STYLE_ID
  style.textContent = STYLE
  if (doc.head) doc.head.appendChild(style)
  else doc.body.appendChild(style)
}

function locate(threads: DiscussionThread[], index: DocumentIndex, doc: Document): Located[] {
  const located: Located[] = []
  for (const thread of threads) {
    const anchorState = normalizeAnchorState(thread.anchorState)
    if (anchorState !== 'anchored' && anchorState !== 'moved') continue
    if (thread.resolvedStart === null || thread.resolvedEnd === null
      || thread.resolvedBlockStart === null || !thread.resolvedBlockKey) continue
    const block = index.blocks.find(item => item.key === thread.resolvedBlockKey)
    if (!block) continue
    const localStart = codePointsToUtf16(block.text, thread.resolvedStart - thread.resolvedBlockStart)
    const localEnd = codePointsToUtf16(block.text, thread.resolvedEnd - thread.resolvedBlockStart)
    if (localStart < 0 || localEnd <= localStart || localStart >= block.origins.length) continue
    const from = block.origins[localStart]
    const to = block.ends[Math.min(localEnd, block.ends.length) - 1]
    const start = nodeAt(block.nodes, from)
    const end = nodeAt(block.nodes, to)
    if (!start || !end) continue
    try {
      const range = doc.createRange()
      range.setStart(start.node, start.offset)
      range.setEnd(end.node, end.offset)
      if (range.collapsed) continue
      located.push({
        thread, threadId: thread.id, range,
        quote: thread.quoteExcerpt || thread.anchor.exact || '批注',
        label: anchorStateLabel(anchorState)
      })
    } catch { /* DOM 变化导致范围失效，跳过该条 */ }
  }
  return located
}

export function attachAnnotationLayer(frame: HTMLIFrameElement,
  options: AnnotationLayerOptions = {}): AnnotationLayer {
  const doc = frame.contentDocument
  const mode = options.forceMode ?? (doc ? detectHighlightMode() : 'none')
  if (!doc) return { mode: 'none', setThreads: () => {}, scrollToThread: () => false, refresh: () => {}, detach: () => {} }

  applyStyle(doc)
  let threads: DiscussionThread[] = []
  let overlay: HTMLElement | null = null
  let observer: MutationObserver | null = null
  let suppress = false
  let refreshTimer: number | undefined
  let selectionTimer: number | undefined
  let lastLocated: Located[] = []
  let scrollRaf: number | null = null
  let pointerDown = false
  let hasActiveSelection = false
  let hoveredThreadId: string | null = null
  const frameWin = doc.defaultView
  const hostEl = frame.parentElement

  const a11yList = (): HTMLElement => {
    let list = doc.getElementById(A11Y_ID)
    if (!list) {
      list = doc.createElement('div')
      list.id = A11Y_ID
      list.className = A11Y_ID
      list.setAttribute('role', 'list')
      doc.body.appendChild(list)
    }
    return list
  }

  const clearHoverState = (emitClear = true): void => {
    const scope = globalThis as unknown as { CSS?: { highlights?: { delete(name: string): void } } }
    scope.CSS?.highlights?.delete(HOVER_HIGHLIGHT)
    if (doc.documentElement) doc.documentElement.style.cursor = ''
    if (hoveredThreadId !== null) {
      hoveredThreadId = null
      if (mode === 'overlay' && lastLocated.length) drawOverlay(lastLocated)
      if (emitClear) options.onHighlightHover?.(null)
    }
  }

  const clearHighlights = (): void => {
    const scope = globalThis as unknown as { CSS?: { highlights?: { delete(name: string): void } } }
    scope.CSS?.highlights?.delete(ACTIVE_HIGHLIGHT)
    scope.CSS?.highlights?.delete(HOVER_HIGHLIGHT)
    doc.querySelectorAll('.kb-annotation-mark').forEach(mark => {
      const parent = mark.parentNode
      if (!parent) return
      while (mark.firstChild) parent.insertBefore(mark.firstChild, mark)
      parent.removeChild(mark)
    })
    overlay?.replaceChildren()
  }

  const drawOverlay = (items: Located[]): void => {
    const host = frame.parentElement
    if (!host) return
    const frameRect = frame.getBoundingClientRect()
    const hostRect = host.getBoundingClientRect()
    const ownerDoc = host.ownerDocument ?? doc
    if (!overlay) {
      overlay = ownerDoc.createElement('div') as HTMLElement
      overlay.className = OVERLAY_CLASS
      host.style.position = host.style.position || 'relative'
      host.appendChild(overlay)
    }
    Object.assign(overlay.style, {
      position: 'absolute',
      left: `${frameRect.left - hostRect.left}px`,
      top: `${frameRect.top - hostRect.top}px`,
      width: `${frameRect.width}px`,
      height: `${frameRect.height}px`,
      overflow: 'hidden',
      pointerEvents: 'none',
      zIndex: '3'
    })
    overlay.replaceChildren()
    for (const item of items) {
      const hovered = hoveredThreadId === item.threadId
      for (const rect of Array.from(item.range.getClientRects?.() ?? [])) {
        if (rect.width <= 0 || rect.height <= 0) continue
        if (frameRect.width > 0 && frameRect.height > 0 && (
          rect.bottom <= 0 || rect.top >= frameRect.height || rect.right <= 0 || rect.left >= frameRect.width
        )) continue
        const mark = ownerDoc.createElement('div')
        Object.assign(mark.style, {
          position: 'absolute',
          left: `${rect.left}px`,
          top: `${rect.top}px`,
          width: `${rect.width}px`,
          height: `${rect.height}px`,
          background: hovered ? 'rgba(245, 166, 35, 0.34)' : 'rgba(245, 166, 35, 0.14)',
          borderBottom: hovered ? '2px solid #d97706' : '2px solid #e59e1b',
          boxSizing: 'border-box',
          borderRadius: '2px'
        })
        overlay.appendChild(mark)
      }
    }
  }

  const drawMarks = (items: Located[]): void => {
    for (const item of items) {
      try {
        const mark = doc.createElement('mark')
        mark.className = 'kb-annotation-mark'
        mark.setAttribute('data-thread-id', item.threadId)
        item.range.surroundContents(mark)
      } catch { /* 跨节点范围无法直接包裹，跳过 */ }
    }
  }

  const syncCssHoverHighlight = (): void => {
    if (mode !== 'css-highlight') return
    const scope = globalThis as unknown as {
      CSS?: { highlights?: { set(name: string, value: unknown): void; delete(name: string): void } }
      Highlight?: new (...ranges: Range[]) => unknown
    }
    if (!scope.CSS?.highlights || !scope.Highlight) return
    if (!hoveredThreadId) {
      scope.CSS.highlights.delete(HOVER_HIGHLIGHT)
      return
    }
    const ranges = lastLocated.filter(item => item.threadId === hoveredThreadId).map(item => item.range)
    if (ranges.length) scope.CSS.highlights.set(HOVER_HIGHLIGHT, new scope.Highlight(...ranges))
    else scope.CSS.highlights.delete(HOVER_HIGHLIGHT)
  }

  const hitTest = (clientX: number, clientY: number): { item: Located; rect: DOMRect } | null => {
    for (let i = lastLocated.length - 1; i >= 0; i--) {
      const item = lastLocated[i]
      for (const rect of Array.from(item.range.getClientRects?.() ?? [])) {
        if (rect.width <= 0 || rect.height <= 0) continue
        if (
          clientX >= rect.left - 1 &&
          clientX <= rect.right + 1 &&
          clientY >= rect.top - 1 &&
          clientY <= rect.bottom + 1
        ) {
          return { item, rect }
        }
      }
    }
    return null
  }

  const refresh = (): void => {
    if (!doc.body) return
    suppress = true
    try {
      clearHighlights()
      const index = buildDocumentIndex(doc)
      const items = locate(threads, index, doc)
      lastLocated = items
      if (mode === 'css-highlight') {
        const scope = globalThis as unknown as {
          CSS?: { highlights?: { set(name: string, value: unknown): void } }
          Highlight?: new (...ranges: Range[]) => unknown
        }
        if (scope.CSS?.highlights && scope.Highlight) {
          scope.CSS.highlights.set(ACTIVE_HIGHLIGHT,
            new scope.Highlight(...items.map(item => item.range)))
          syncCssHoverHighlight()
        }
      } else if (mode === 'overlay') drawOverlay(items)
      else if (mode === 'mark') drawMarks(items)

      const list = a11yList()
      list.replaceChildren()
      for (const item of items) {
        const entry = doc.createElement('span')
        entry.setAttribute('role', 'listitem')
        entry.setAttribute('tabindex', '0')
        entry.setAttribute('data-thread-id', item.threadId)
        entry.setAttribute('aria-label', `批注：${item.quote}；${item.label}`)
        entry.textContent = `批注：${item.quote}（${item.label}）`
        list.appendChild(entry)
      }
    } finally { suppress = false }
  }

  const evaluateSelection = (): void => {
    if (!options.onSelection && !options.onSelectionClear) return
    const selection = serializeSelection(doc, {
      maxQuoteLength: options.maxQuoteLength, contextLength: options.contextLength
    })
    if (selection) {
      hasActiveSelection = true
      const rect = selectionRect(frame, doc)
      options.onSelection?.(rect ? { ...selection, rect } : selection)
    } else if (hasActiveSelection) {
      hasActiveSelection = false
      options.onSelectionClear?.()
    }
  }

  const onSelectionChanged = (): void => {
    if (!options.onSelection && !options.onSelectionClear) return
    if (pointerDown) return
    window.clearTimeout(selectionTimer)
    selectionTimer = window.setTimeout(evaluateSelection, 120)
  }

  const onPointerDown = (): void => {
    pointerDown = true
    window.clearTimeout(selectionTimer)
  }

  const onPointerRelease = (): void => {
    pointerDown = false
    window.clearTimeout(selectionTimer)
    selectionTimer = window.setTimeout(evaluateSelection, 40)
  }

  const onMouseMove = (event: MouseEvent): void => {
    if (!lastLocated.length || (event.buttons & 1) !== 0) {
      if (hoveredThreadId !== null) clearHoverState()
      return
    }
    const hit = hitTest(event.clientX, event.clientY)
    if (!hit) {
      if (hoveredThreadId !== null) clearHoverState()
      return
    }
    if (doc.documentElement) doc.documentElement.style.cursor = 'pointer'
    const changed = hoveredThreadId !== hit.item.threadId
    hoveredThreadId = hit.item.threadId
    if (changed) {
      if (mode === 'css-highlight') syncCssHoverHighlight()
      else if (mode === 'overlay') drawOverlay(lastLocated)
    }
    options.onHighlightHover?.({
      thread: hit.item.thread,
      threadId: hit.item.threadId,
      rect: toViewportRect(frame, hit.rect)
    })
  }

  const onMouseLeave = (): void => {
    clearHoverState()
  }

  const onKeyDown = (event: KeyboardEvent): void => {
    if (event.key === 'Escape' && hasActiveSelection) {
      hasActiveSelection = false
      options.onSelectionClear?.()
      return
    }
    if ((event.key === 'c' || event.key === 'C') && !event.ctrlKey && !event.metaKey && !event.altKey) {
      if (!hasActiveSelection) return
      const target = event.target as HTMLElement | null
      if (target && (target.tagName === 'INPUT' || target.tagName === 'TEXTAREA' || target.isContentEditable)) {
        return
      }
      event.preventDefault()
      options.onQuickComment?.()
    }
  }

  const onClick = (event: Event): void => {
    const sel = doc.getSelection?.()
    if (sel && !sel.isCollapsed) return
    const target = event.target as Element | null
    const domId = target?.closest?.('[data-thread-id]')?.getAttribute('data-thread-id')
    if (domId) {
      clearHoverState()
      options.onHighlightClick?.(domId)
      return
    }
    const mouse = event as MouseEvent
    if (typeof mouse.clientX === 'number' && typeof mouse.clientY === 'number') {
      const hit = hitTest(mouse.clientX, mouse.clientY)
      if (hit) {
        clearHoverState()
        options.onHighlightClick?.(hit.item.threadId)
      }
    }
  }

  const onScroll = (): void => {
    if (hoveredThreadId !== null) clearHoverState()
    if (mode === 'overlay' && lastLocated.length) {
      if (scrollRaf !== null) window.cancelAnimationFrame(scrollRaf)
      scrollRaf = window.requestAnimationFrame(() => {
        scrollRaf = null
        drawOverlay(lastLocated)
      })
    }
    if (hasActiveSelection) evaluateSelection()
  }

  doc.addEventListener('selectionchange', onSelectionChanged)
  doc.addEventListener('mousedown', onPointerDown)
  doc.addEventListener('mouseup', onPointerRelease)
  doc.addEventListener('touchend', onPointerRelease)
  doc.addEventListener('mousemove', onMouseMove as EventListener)
  doc.addEventListener('mouseleave', onMouseLeave)
  doc.addEventListener('keydown', onKeyDown as EventListener)
  doc.addEventListener('click', onClick)
  doc.addEventListener('scroll', onScroll, { passive: true })
  frameWin?.addEventListener('scroll', onScroll, { passive: true })
  frameWin?.addEventListener('blur', onMouseLeave)
  hostEl?.addEventListener('scroll', onScroll, { passive: true })
  window.addEventListener('scroll', onScroll, { passive: true })
  window.addEventListener('resize', refresh)
  observer = new MutationObserver(() => {
    if (suppress) return
    window.clearTimeout(refreshTimer)
    refreshTimer = window.setTimeout(refresh, 150)
  })
  observer.observe(doc.body, { childList: true, subtree: true, characterData: true })

  const scrollToThread = (threadId: string): boolean => {
    if (!threadId) return false
    const item = lastLocated.find(entry => entry.threadId === threadId)
    if (item) {
      const startContainer = item.range.startContainer
      const el = startContainer.nodeType === Node.ELEMENT_NODE
        ? (startContainer as Element)
        : startContainer.parentElement
      if (el?.scrollIntoView) {
        el.scrollIntoView({ block: 'center', behavior: 'smooth' })
        return true
      }
      const box = item.range.getBoundingClientRect?.()
      if (box && frameWin?.scrollTo) {
        const top = (frameWin.scrollY ?? 0) + box.top - ((frameWin.innerHeight ?? 0) / 2)
        frameWin.scrollTo({ top: Math.max(0, top), behavior: 'smooth' })
        return true
      }
    }
    const escaped = typeof CSS !== 'undefined' && typeof CSS.escape === 'function'
      ? CSS.escape(threadId)
      : threadId.replace(/"/g, '\\"')
    const mark = doc.querySelector<HTMLElement>(`.kb-annotation-mark[data-thread-id="${escaped}"]`)
    if (mark?.scrollIntoView) {
      mark.scrollIntoView({ block: 'center', behavior: 'smooth' })
      return true
    }
    return false
  }

  return {
    mode,
    setThreads(next: DiscussionThread[]): void { threads = next; refresh() },
    scrollToThread,
    refresh,
    detach(): void {
      window.clearTimeout(refreshTimer)
      window.clearTimeout(selectionTimer)
      if (scrollRaf !== null) window.cancelAnimationFrame(scrollRaf)
      scrollRaf = null
      observer?.disconnect()
      doc.removeEventListener('selectionchange', onSelectionChanged)
      doc.removeEventListener('mousedown', onPointerDown)
      doc.removeEventListener('mouseup', onPointerRelease)
      doc.removeEventListener('touchend', onPointerRelease)
      doc.removeEventListener('mousemove', onMouseMove as EventListener)
      doc.removeEventListener('mouseleave', onMouseLeave)
      doc.removeEventListener('keydown', onKeyDown as EventListener)
      doc.removeEventListener('click', onClick)
      doc.removeEventListener('scroll', onScroll)
      frameWin?.removeEventListener('scroll', onScroll)
      frameWin?.removeEventListener('blur', onMouseLeave)
      hostEl?.removeEventListener('scroll', onScroll)
      window.removeEventListener('scroll', onScroll)
      window.removeEventListener('resize', refresh)
      lastLocated = []
      suppress = true
      clearHoverState(false)
      clearHighlights()
      doc.getElementById(A11Y_ID)?.remove()
      doc.getElementById(STYLE_ID)?.remove()
      overlay?.remove()
      overlay = null
    }
  }
}
