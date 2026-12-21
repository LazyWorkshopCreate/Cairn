import { describe, expect, it, vi } from 'vitest'
import {
  normalizeAnchorState,
  normalizeDiscussionThread,
  normalizeThreadState,
  type DiscussionThread,
} from '../discussions'
import { attachAnnotationLayer, detectHighlightMode, normalizeWithMap, serializeSelection } from './annotationLayer'

describe('kb-nt-v1 front-end normalization', () => {
  it('folds whitespace and keeps an origin map back to the raw text', () => {
    const { text, origins } = normalizeWithMap('  A\r\n  B  ')
    expect(text).toBe('A B')
    expect(origins.length).toBe(text.length)
    expect(origins.every(value => value >= 0 && value <= 10)).toBe(true)
  })

  it('counts emoji as one code point and keeps both UTF-16 origins', () => {
    const { text, origins } = normalizeWithMap('甲😀乙')
    expect(text).toBe('甲😀乙')
    expect(origins).toEqual([0, 1, 1, 3])
  })

  it('falls back to overlay when CSS Custom Highlight API is unavailable', () => {
    expect(detectHighlightMode()).toBe('overlay')
  })

  it('serializes an in-block selection into a code-point anchor', () => {
    document.body.innerHTML =
      '<article class="knowledge-preview"><p data-kb-block="b0">甲😀乙丙丁</p></article>'
    const text = document.querySelector('p')!.firstChild as Text
    const range = document.createRange()
    range.setStart(text, 1)
    range.setEnd(text, 4)
    const selection = document.getSelection()
    selection?.removeAllRanges()
    selection?.addRange(range)

    const result = serializeSelection(document)
    expect(result).not.toBeNull()
    expect(result?.quote).toBe('😀乙')
    expect(result?.anchor.exact).toBe('😀乙')
    expect(result?.anchor.prefix).toBe('甲')
    expect(result?.anchor.suffix).toBe('丙丁')
    expect(result?.anchor.start).toBe(1)
    expect(result?.anchor.end).toBe(3)
    expect(result?.anchor.blockKey).toBe('b0')
    expect(result?.anchor.coordinateUnit).toBe('unicode-code-point')
    expect(result?.anchor.normalizationProfile).toBe('kb-nt-v1')
  })

  it('rejects cross-block and empty selections', () => {
    document.body.innerHTML = '<article class="knowledge-preview">' +
      '<p data-kb-block="b0">第一段</p><p data-kb-block="b1">第二段</p></article>'
    const first = document.querySelector('[data-kb-block="b0"]')!.firstChild as Text
    const second = document.querySelector('[data-kb-block="b1"]')!.firstChild as Text
    const range = document.createRange()
    range.setStart(first, 0)
    range.setEnd(second, 1)
    const selection = document.getSelection()
    selection?.removeAllRanges()
    selection?.addRange(range)
    expect(serializeSelection(document)).toBeNull()

    selection?.removeAllRanges()
    const collapsed = document.createRange()
    collapsed.setStart(first, 1)
    collapsed.collapse(true)
    selection?.addRange(collapsed)
    expect(serializeSelection(document)).toBeNull()
  })

  it('ignores rendered math nodes when serializing adjacent text selections in the same paragraph', () => {
    document.body.innerHTML =
      '<article class="knowledge-preview"><p data-kb-block="b0">计算 ' +
      '<span class="knowledge-math-inline" data-math-rendered="true"><span class="katex"><span class="katex-mathml">Sm</span><span class="katex-html">Sm</span></span></span>' +
      ' 后的净收益。</p></article>'
    const p = document.querySelector('p')!
    const suffixText = p.lastChild as Text
    const range = document.createRange()
    range.setStart(suffixText, 1)
    range.setEnd(suffixText, 4)
    const selection = document.getSelection()
    selection?.removeAllRanges()
    selection?.addRange(range)

    const result = serializeSelection(document)
    expect(result).not.toBeNull()
    expect(result?.quote).toBe('后的净')
    expect(result?.anchor.prefix).toBe('计算 ')
    expect(result?.anchor.start).toBe(3)
    expect(result?.anchor.end).toBe(6)
  })

  it('scrolls matched thread highlight into view via scrollToThread', () => {
    const iframe = document.createElement('iframe')
    document.body.append(iframe)
    const innerDoc = iframe.contentDocument ?? document
    if (!iframe.contentDocument) {
      Object.defineProperty(iframe, 'contentDocument', { value: innerDoc, configurable: true })
    }
    innerDoc.body.innerHTML = '<article class="knowledge-preview"><p data-kb-block="b0">第一段可批注内容</p></article>'
    const p = innerDoc.querySelector('p')!
    const scrollIntoViewMock = vi.fn()
    p.scrollIntoView = scrollIntoViewMock

    const layer = attachAnnotationLayer(iframe, {})
    expect(layer).not.toBeNull()
    layer!.setThreads([
      {
        id: 'thread-1',
        state: 'open',
        anchorState: 'anchored',
        anchorKind: 1,
        sourceRevisionId: 'rev-1',
        version: 1,
        createdAt: '2026-12-01T00:00:00Z',
        lastActivityAt: '2026-12-01T00:00:00Z',
        anchor: {
          kind: 'text_quote',
          exact: '可批注内容',
          start: 3,
          end: 8,
          blockKey: 'b0',
        },
        resolvedStart: 3,
        resolvedEnd: 8,
        resolvedBlockKey: 'b0',
        resolvedBlockStart: 0,
        quoteExcerpt: '可批注内容',
        commentCount: 1,
        comments: [],
      },
    ])

    expect(layer!.scrollToThread('missing-id')).toBe(false)
    expect(layer!.scrollToThread('thread-1')).toBe(true)
    expect(scrollIntoViewMock).toHaveBeenCalledWith({ block: 'center', behavior: 'smooth' })
    layer!.detach()
    iframe.remove()
  })

  it('keeps accessible annotations stable until an actual document change', async () => {
    expect([0, 1, 2, 3, 99, 'Anchored', 'MOVED', '2'].map(normalizeAnchorState)).toEqual([
      'unanchored',
      'anchored',
      'moved',
      'orphaned',
      'unanchored',
      'anchored',
      'moved',
      'moved',
    ])
    expect([0, 1, 2, 99, 'Open', 'RESOLVED', '1'].map(normalizeThreadState)).toEqual([
      'open',
      'resolved',
      'archived',
      'open',
      'open',
      'resolved',
      'resolved',
    ])

    const normalized = normalizeDiscussionThread({
      id: 'thread-num',
      state: 0 as unknown as DiscussionThread['state'],
      anchorState: 1 as unknown as DiscussionThread['anchorState'],
      anchorKind: 1,
      sourceRevisionId: 'rev-1',
      version: 1,
      createdAt: '2026-12-01T00:00:00Z',
      lastActivityAt: '2026-12-01T00:00:00Z',
      anchor: {
        kind: 'text_quote',
        exact: '可批注内容',
        start: 3,
        end: 8,
        blockKey: 'b0',
      },
      resolvedStart: 3,
      resolvedEnd: 8,
      resolvedBlockKey: 'b0',
      resolvedBlockStart: 0,
      quoteExcerpt: '可批注内容',
      commentCount: 1,
      comments: [],
    })
    expect(normalized.state).toBe('open')
    expect(normalized.anchorState).toBe('anchored')

    const iframe = document.createElement('iframe')
    document.body.append(iframe)
    const innerDoc = iframe.contentDocument ?? document
    if (!iframe.contentDocument) {
      Object.defineProperty(iframe, 'contentDocument', { value: innerDoc, configurable: true })
    }
    innerDoc.body.innerHTML = '<article class="knowledge-preview"><p data-kb-block="b0">第一段可批注内容</p></article>'
    const p = innerDoc.querySelector('p')!
    const scrollIntoViewMock = vi.fn()
    p.scrollIntoView = scrollIntoViewMock

    const layer = attachAnnotationLayer(iframe, {})
    layer.setThreads([
      {
        ...normalized,
        state: 0 as unknown as DiscussionThread['state'],
        anchorState: 1 as unknown as DiscussionThread['anchorState'],
      },
    ])

    const a11yEntry = innerDoc.querySelector('#kb-annotation-a11y [data-thread-id="thread-num"]')
    expect(a11yEntry).not.toBeNull()
    expect(layer.scrollToThread('thread-num')).toBe(true)
    expect(scrollIntoViewMock).toHaveBeenCalledWith({ block: 'center', behavior: 'smooth' })
    vi.useFakeTimers()
    try {
      // Allow the observer to deliver mutations and the 150 ms debounce to expire.
      await vi.advanceTimersByTimeAsync(400)
      expect(a11yEntry?.isConnected).toBe(true)
      innerDoc.body.append(innerDoc.createElement('p'))
      await vi.advanceTimersByTimeAsync(400)
      expect(a11yEntry?.isConnected).toBe(false)
      const replacement = innerDoc.querySelector('#kb-annotation-a11y [data-thread-id="thread-num"]')
      await vi.advanceTimersByTimeAsync(400)
      expect(replacement?.isConnected).toBe(true)
    } finally {
      vi.useRealTimers()
      layer.detach()
      iframe.remove()
    }
  })
})
