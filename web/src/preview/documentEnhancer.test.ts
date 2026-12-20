import { afterEach, describe, expect, it, vi } from 'vitest'
import { enhancePreviewDocument } from './documentEnhancer'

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
})
