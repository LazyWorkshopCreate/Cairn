import { describe, expect, it, vi } from 'vitest'
import { attachAnnotationLayer, normalizeWithRanges, serializeSelection } from './annotationLayer'
import type { DiscussionThread } from '../discussions'

function makeThread(overrides: Partial<DiscussionThread>): DiscussionThread {
  return {
    id: 't-1',
    state: 'open',
    anchorState: 'anchored',
    anchorKind: 1,
    sourceRevisionId: 'rev-1',
    version: 1,
    createdAt: '',
    lastActivityAt: '',
    resolvedStart: 0,
    resolvedEnd: 1,
    resolvedBlockStart: 0,
    resolvedBlockKey: 'p1',
    quoteExcerpt: 'x',
    commentCount: 1,
    comments: null,
    anchor: {
      kind: 'text_quote',
      exact: 'x',
      start: 0,
      end: 1,
      blockKey: 'p1',
    },
    ...overrides,
  }
}

function makeHostedFrame(html: string): { host: HTMLElement; frame: HTMLIFrameElement; doc: Document } {
  const host = document.createElement('div')
  host.style.position = 'relative'
  const frame = document.createElement('iframe')
  host.appendChild(frame)
  document.body.appendChild(host)

  const doc = frame.contentDocument ?? document
  doc.body.innerHTML = html
  Object.defineProperty(frame, 'contentDocument', { configurable: true, value: doc })
  vi.spyOn(frame, 'getBoundingClientRect').mockReturnValue({
    left: 20,
    top: 40,
    width: 300,
    height: 120,
    right: 320,
    bottom: 160,
    x: 20,
    y: 40,
    toJSON: () => ({}),
  })
  vi.spyOn(host, 'getBoundingClientRect').mockReturnValue({
    left: 10,
    top: 10,
    width: 320,
    height: 200,
    right: 330,
    bottom: 210,
    x: 10,
    y: 10,
    toJSON: () => ({}),
  })
  return { host, frame, doc }
}

describe('annotationLayer F-22 fixes', () => {
  it('maps end-of-block character and surrogate pair code points to full raw UTF-16 ranges', () => {
    const mapped = normalizeWithRanges('a😀')
    expect(mapped.text).toBe('a😀')
    expect(mapped.origins).toEqual([0, 1, 1])
    expect(mapped.ends).toEqual([1, 3, 3])

    const { frame, doc, host } = makeHostedFrame('<p data-kb-block="p1" data-kb-block-index="0">a😀</p>')
    const layer = attachAnnotationLayer(frame, { forceMode: 'mark' })
    layer.setThreads([
      makeThread({
        id: 't-emoji',
        resolvedStart: 1,
        resolvedEnd: 2,
        resolvedBlockStart: 0,
        resolvedBlockKey: 'p1',
        quoteExcerpt: '😀',
      }),
    ])

    const marks = doc.querySelectorAll('mark.kb-annotation-mark')
    expect(marks).toHaveLength(1)
    expect(marks[0].textContent).toBe('😀')

    layer.detach()
    host.remove()
  })

  it('slices serializeSelection prefix and suffix by Unicode code points without splitting surrogate pairs', () => {
    document.body.innerHTML = '<article class="knowledge-preview"><p data-kb-block="p1" data-kb-block-index="0">😀abc😀</p></article>'
    const textNode = document.querySelector('p')!.firstChild as Text
    const range = document.createRange()
    range.setStart(textNode, 2) // start after leading 😀
    range.setEnd(textNode, 5) // select 'abc'
    const selSpy = vi.spyOn(document, 'getSelection').mockReturnValue({
      rangeCount: 1,
      isCollapsed: false,
      getRangeAt: () => range,
    } as unknown as Selection)

    try {
      const result = serializeSelection(document, { contextLength: 4 })
      expect(result).not.toBeNull()
      expect(result?.quote).toBe('abc')
      expect(result?.anchor.prefix).toBe('😀')
      expect(result?.anchor.suffix).toBe('😀')
    } finally {
      selSpy.mockRestore()
      document.body.innerHTML = ''
    }
  })

  it('clips overlay marks to iframe bounds and redraws overlay on document scroll', async () => {
    const { host, frame, doc } = makeHostedFrame('<p data-kb-block="p1" data-kb-block-index="0">hello</p>')
    let currentTop = 30
    const origCreateRange = doc.createRange.bind(doc)
    vi.spyOn(doc, 'createRange').mockImplementation(() => {
      const r = origCreateRange()
      const node = doc.querySelector('p')!.firstChild as Text
      r.setStart(node, 0)
      r.setEnd(node, 5)
      vi.spyOn(r, 'getClientRects').mockImplementation(
        () =>
          [
            {
              left: 10,
              top: currentTop,
              width: 40,
              height: 16,
              right: 50,
              bottom: currentTop + 16,
              x: 10,
              y: currentTop,
              toJSON: () => ({}),
            },
          ] as unknown as DOMRectList,
      )
      return r
    })

    const layer = attachAnnotationLayer(frame, { forceMode: 'overlay' })
    layer.setThreads([makeThread({ resolvedStart: 0, resolvedEnd: 5, resolvedBlockStart: 0 })])

    const overlay = host.querySelector('.kb-annotation-overlay') as HTMLElement
    expect(overlay).not.toBeNull()
    expect(overlay.style.overflow).toBe('hidden')
    expect(overlay.style.left).toBe('10px')
    expect(overlay.style.top).toBe('30px')
    expect(overlay.children).toHaveLength(1)
    expect((overlay.firstElementChild as HTMLElement).style.top).toBe('30px')

    // Scroll inside frame -> mark moves and off-screen rect is clipped
    currentTop = 15
    doc.dispatchEvent(new Event('scroll'))
    await new Promise((resolve) => window.requestAnimationFrame(() => resolve(undefined)))
    expect((overlay.firstElementChild as HTMLElement).style.top).toBe('15px')

    currentTop = -30
    doc.dispatchEvent(new Event('scroll'))
    await new Promise((resolve) => window.requestAnimationFrame(() => resolve(undefined)))
    expect(overlay.children).toHaveLength(0)

    layer.detach()
    host.remove()
  })
})
