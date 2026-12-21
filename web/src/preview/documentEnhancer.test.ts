import { afterEach, describe, expect, it, vi } from 'vitest'
import { enhancePreviewDocument, releasePreviewDocument } from './documentEnhancer'

function createPreviewFrame(hostDoc: Document = document) {
  const doc = hostDoc.implementation.createHTMLDocument('preview')
  doc.body.innerHTML = '<article class="knowledge-preview markdown-body"><p>正文内容</p></article>'
  const frame = {
    ownerDocument: hostDoc,
    contentDocument: doc
  } as unknown as HTMLIFrameElement
  return { doc, frame }
}

describe('documentEnhancer compact typography scoping', () => {
  afterEach(() => {
    delete document.documentElement.dataset.layout
    vi.restoreAllMocks()
    vi.unstubAllGlobals()
  })

  it('keeps 16px preview rules scoped to data-preview-compact and does not activate under wide or medium desktop layouts', async () => {
    for (const layout of ['wide', 'medium'] as const) {
      document.documentElement.dataset.layout = layout
      const { doc, frame } = createPreviewFrame()

      enhancePreviewDocument(frame)
      await Promise.resolve()

      expect(doc.documentElement.getAttribute('data-preview-compact')).toBeNull()
      const css = doc.getElementById('preview-enhance-style')?.textContent ?? ''
      expect(css).not.toContain('@media (max-width: 1024px)')
      expect(css).toContain('html[data-preview-compact="true"] .knowledge-preview.markdown-body { font-size: 16px; line-height: 1.7; }')
    }
  })

  it('activates data-preview-compact under compact layout and updates dynamically when host data-layout changes', async () => {
    document.documentElement.dataset.layout = 'compact'
    const { doc, frame } = createPreviewFrame()

    enhancePreviewDocument(frame)
    await Promise.resolve()
    expect(doc.documentElement.getAttribute('data-preview-compact')).toBe('true')

    document.documentElement.dataset.layout = 'wide'
    await vi.waitFor(() => {
      expect(doc.documentElement.getAttribute('data-preview-compact')).toBeNull()
    })

    document.documentElement.dataset.layout = 'compact'
    await vi.waitFor(() => {
      expect(doc.documentElement.getAttribute('data-preview-compact')).toBe('true')
    })
  })

  it('detaches resize and layout listeners from discarded documents', async () => {
    document.documentElement.dataset.layout = 'wide'
    const { doc, frame } = createPreviewFrame()
    enhancePreviewDocument(frame)
    document.documentElement.dataset.layout = 'compact'
    await vi.waitFor(() => expect(doc.documentElement.getAttribute('data-preview-compact')).toBe('true'))
    releasePreviewDocument(frame)
    document.documentElement.dataset.layout = 'wide'
    window.dispatchEvent(new Event('resize'))
    await Promise.resolve()
    expect(doc.documentElement.getAttribute('data-preview-compact')).toBe('true')
  })

  it('falls back to host viewport dimensions via resolveLayoutLevel when host data-layout is unset', async () => {
    delete document.documentElement.dataset.layout
    const widthSpy = vi.spyOn(window, 'innerWidth', 'get')
    const heightSpy = vi.spyOn(window, 'innerHeight', 'get')
    heightSpy.mockReturnValue(800)

    widthSpy.mockReturnValue(430)
    const compactCase = createPreviewFrame()
    enhancePreviewDocument(compactCase.frame)
    await Promise.resolve()
    expect(compactCase.doc.documentElement.getAttribute('data-preview-compact')).toBe('true')

    widthSpy.mockReturnValue(1280)
    const wideCase = createPreviewFrame()
    enhancePreviewDocument(wideCase.frame)
    await Promise.resolve()
    expect(wideCase.doc.documentElement.getAttribute('data-preview-compact')).toBeNull()
  })

  it('wraps tables with a dedicated scroll container outside the zoom row and emits wide-table hints on the first scan', async () => {
    document.documentElement.dataset.layout = 'compact'
    const { doc, frame } = createPreviewFrame()
    const article = doc.querySelector('article')!
    article.innerHTML = '<table><thead><tr><th>列一</th><th>列二</th></tr></thead><tbody><tr><td>很长的内容</td><td>更多内容</td></tr></tbody></table>'
    const fakeWin = {
      getComputedStyle: (el: Element) => ({ overflowX: el.classList?.contains('preview-table-scroll') ? 'auto' : 'visible' }),
      addEventListener: () => {},
      removeEventListener: () => {},
      setTimeout: () => 0,
      clearTimeout: () => {},
    }
    Object.defineProperty(doc, 'defaultView', { configurable: true, value: fakeWin })
    const proto = doc.createElement('div').constructor.prototype
    const origScroll = Object.getOwnPropertyDescriptor(proto, 'scrollWidth')
    const origClient = Object.getOwnPropertyDescriptor(proto, 'clientWidth')
    Object.defineProperty(proto, 'scrollWidth', { configurable: true, get() { return this.classList?.contains('preview-table-scroll') ? 600 : 0 } })
    Object.defineProperty(proto, 'clientWidth', { configurable: true, get() { return this.classList?.contains('preview-table-scroll') ? 320 : 0 } })
    try {
      enhancePreviewDocument(frame)
      await Promise.resolve()
      const wrapper = doc.querySelector('.preview-zoomable-table')
      const row = wrapper?.querySelector(':scope > .preview-zoom-row')
      const scroller = wrapper?.querySelector(':scope > .preview-table-scroll')
      expect(row).not.toBeNull()
      expect(scroller?.querySelector(':scope > table')).not.toBeNull()
      expect(row?.querySelector('.preview-wide-hint')?.textContent).toBe('表格可左右滑动查看完整内容')
      expect(doc.getElementById('preview-enhance-style')?.textContent).toContain('@media (prefers-reduced-motion: reduce)')
    } finally {
      if (origScroll) Object.defineProperty(proto, 'scrollWidth', origScroll)
      else delete (proto as Record<string, unknown>).scrollWidth
      if (origClient) Object.defineProperty(proto, 'clientWidth', origClient)
      else delete (proto as Record<string, unknown>).clientWidth
    }
  })
})
