import { releasePreviewDocument, type PreviewContentPayload } from '../preview/documentEnhancer'
import { applyPreviewEnhancements } from '../preview/renderPreviewEnhancements'

const FRAME_STYLE_ID = 'knowledge-share-frame-style'
const FRAME_LAYOUT_CSS = `
html { overflow-y: hidden; }
body { overflow-x: auto; overflow-y: hidden; }
.knowledge-preview { min-height: 0 !important; }
`
const MIN_FRAME_HEIGHT = 320

export interface MountShareFrameOptions {
  onOpenContent?: (payload: PreviewContentPayload) => void
}

function isReadyShareDocument(doc: Document | null | undefined): doc is Document {
  if (!doc?.body || doc.readyState !== 'complete') return false
  return doc.URL === 'about:srcdoc' || doc.body.querySelector('.knowledge-preview') !== null || doc.body.children.length > 0
}

function ensureFrameStyle(doc: Document): void {
  if (doc.getElementById(FRAME_STYLE_ID)) return
  const style = doc.createElement('style')
  style.id = FRAME_STYLE_ID
  style.textContent = FRAME_LAYOUT_CSS
  const target = doc.head ?? doc.documentElement
  target?.append(style)
}

function measureContentHeight(doc: Document): number {
  const article = doc.body?.querySelector('.knowledge-preview') as HTMLElement | null
  const articleBottom = article?.getBoundingClientRect().bottom ?? 0
  const bodyRect = doc.body?.getBoundingClientRect().height ?? 0
  const bodyScroll = doc.body?.scrollHeight ?? 0
  const docScroll = doc.documentElement?.scrollHeight ?? 0
  const measured = Math.max(articleBottom, bodyRect)
  return Math.max(MIN_FRAME_HEIGHT, Math.ceil(measured > 0 ? measured : Math.max(bodyScroll, docScroll)))
}

/**
 * 挂载公开分享页面的隔离预览 iframe：同步自适应高度，并在文档就绪后渲染 Mermaid 图表、KaTeX 公式及放大交互。
 */
export function mountShareFrame(
  frame: HTMLIFrameElement,
  options: MountShareFrameOptions = {}
): () => void {
  const enhancedDocs = new WeakSet<Document>()
  let activeObserver: ResizeObserver | null = null
  let activeImageCleanup: (() => void) | null = null
  let disposed = false

  const syncHeight = () => {
    if (disposed) return
    const doc = frame.contentDocument
    if (!doc?.body) return
    frame.style.height = `${measureContentHeight(doc)}px`
  }

  const bindObservers = (doc: Document) => {
    activeObserver?.disconnect()
    activeImageCleanup?.()
    if (typeof ResizeObserver !== 'undefined') {
      const observer = new ResizeObserver(() => syncHeight())
      observer.observe(doc.body)
      if (doc.documentElement) observer.observe(doc.documentElement)
      activeObserver = observer
    }
    const mediaElements = Array.from(doc.querySelectorAll('img'))
    const onAssetSettled = () => syncHeight()
    for (const img of mediaElements) {
      if (!img.complete) {
        img.addEventListener('load', onAssetSettled, { once: true })
        img.addEventListener('error', onAssetSettled, { once: true })
      }
    }
    activeImageCleanup = () => {
      for (const img of mediaElements) {
        img.removeEventListener('load', onAssetSettled)
        img.removeEventListener('error', onAssetSettled)
      }
    }
  }

  const processCurrentDocument = async () => {
    if (disposed) return
    let doc: Document | null = null
    try {
      doc = frame.contentDocument ?? frame.contentWindow?.document ?? null
    } catch {
      return
    }
    if (!isReadyShareDocument(doc)) return
    ensureFrameStyle(doc)
    bindObservers(doc)
    syncHeight()
    if (enhancedDocs.has(doc)) return
    enhancedDocs.add(doc)
    const isMarkdown = frame.dataset.nodeKind === 'markdown'
    await applyPreviewEnhancements(frame, {
      isMarkdown,
      onOpenContent: options.onOpenContent
    })
    if (!disposed && frame.contentDocument === doc) {
      syncHeight()
    }
  }

  const onFrameLoad = () => {
    void processCurrentDocument()
  }
  const onWindowResize = () => syncHeight()

  frame.addEventListener('load', onFrameLoad)
  window.addEventListener('resize', onWindowResize, { passive: true })
  void processCurrentDocument()

  return () => {
    disposed = true
    releasePreviewDocument(frame)
    frame.removeEventListener('load', onFrameLoad)
    window.removeEventListener('resize', onWindowResize)
    activeObserver?.disconnect()
    activeObserver = null
    activeImageCleanup?.()
    activeImageCleanup = null
  }
}
