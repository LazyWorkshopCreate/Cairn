import { createApp, h, nextTick, ref } from 'vue'
import { afterEach, describe, expect, it, vi } from 'vitest'
import {
  attachAnnotationLayer,
  type AnnotationHoverEvent,
  type AnnotationSelection,
} from './annotationLayer'
import SelectionCommentPopover from './SelectionCommentPopover.vue'
import ThreadHoverPreview from './ThreadHoverPreview.vue'
import type { DiscussionThread } from '../discussions'

function makeThread(overrides: Partial<DiscussionThread> = {}): DiscussionThread {
  return {
    id: 't-inline-1',
    state: 'open',
    anchorState: 'anchored',
    anchorKind: 1,
    sourceRevisionId: 'rev-1',
    version: 1,
    createdAt: '2026-11-14T10:00:00Z',
    lastActivityAt: '2026-11-14T10:05:00Z',
    resolvedStart: 0,
    resolvedEnd: 5,
    resolvedBlockStart: 0,
    resolvedBlockKey: 'p1',
    quoteExcerpt: 'hello',
    commentCount: 1,
    comments: [
      {
        id: 'c-1',
        authorDisplayName: 'Alice',
        isOwn: true,
        body: '这里需要补充示例说明',
        deleted: false,
        createdAt: '2026-11-14T10:05:00Z',
        version: 1,
      },
    ],
    anchor: {
      kind: 'text_quote',
      exact: 'hello',
      start: 0,
      end: 5,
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
    width: 400,
    height: 200,
    right: 420,
    bottom: 240,
    x: 20,
    y: 40,
    toJSON: () => ({}),
  })
  vi.spyOn(host, 'getBoundingClientRect').mockReturnValue({
    left: 10,
    top: 10,
    width: 420,
    height: 240,
    right: 430,
    bottom: 250,
    x: 10,
    y: 10,
    toJSON: () => ({}),
  })
  return { host, frame, doc }
}

describe('inline comments, underlines, hover preview, and click-to-open (#2)', () => {
  const cleanups: Array<() => void> = []

  afterEach(() => {
    for (const cleanup of cleanups.splice(0)) cleanup()
  })

  function mountComponent(renderFn: () => ReturnType<typeof h>): HTMLElement {
    const host = document.createElement('div')
    document.body.append(host)
    const app = createApp({ render: renderFn })
    app.mount(host)
    cleanups.push(() => {
      app.unmount()
      host.remove()
    })
    return host
  }

  it('draws underline indicator and dispatches hover preview & click-to-open via coordinate hit-testing', () => {
    const { host, frame, doc } = makeHostedFrame('<p data-kb-block="p1">hello world</p>')
    cleanups.push(() => host.remove())

    const origCreateRange = doc.createRange.bind(doc)
    vi.spyOn(doc, 'createRange').mockImplementation(() => {
      const r = origCreateRange()
      vi.spyOn(r, 'getClientRects').mockReturnValue([
        {
          left: 12,
          top: 18,
          width: 48,
          height: 18,
          right: 60,
          bottom: 36,
          x: 12,
          y: 18,
          toJSON: () => ({}),
        },
      ] as unknown as DOMRectList)
      return r
    })

    const hoverEvents: Array<AnnotationHoverEvent | null> = []
    const clickIds: string[] = []
    const layer = attachAnnotationLayer(frame, {
      forceMode: 'overlay',
      onHighlightHover: event => hoverEvents.push(event),
      onHighlightClick: id => clickIds.push(id),
    })
    cleanups.push(() => layer.detach())

    const styleEl = doc.getElementById('kb-annotation-style')
    expect(styleEl?.textContent).toContain('text-decoration: underline')

    const thread = makeThread()
    layer.setThreads([thread])

    const overlayMark = host.querySelector('.kb-annotation-overlay > div') as HTMLElement
    expect(overlayMark).not.toBeNull()
    expect(overlayMark.style.borderBottom).toContain('2px solid')

    // Hover inside annotated rect
    doc.dispatchEvent(new MouseEvent('mousemove', { clientX: 30, clientY: 25, bubbles: true }))
    expect(hoverEvents).toHaveLength(1)
    expect(hoverEvents[0]?.threadId).toBe('t-inline-1')
    expect(hoverEvents[0]?.rect.left).toBe(32) // frame.left (20) + rect.left (12)
    expect(hoverEvents[0]?.rect.top).toBe(58)  // frame.top (40) + rect.top (18)

    // Hover outside annotated rect -> emits null
    doc.dispatchEvent(new MouseEvent('mousemove', { clientX: 200, clientY: 100, bubbles: true }))
    expect(hoverEvents[hoverEvents.length - 1]).toBeNull()

    // Click inside annotated rect (collapsed selection) -> opens panel
    const getSelSpy = vi.spyOn(doc, 'getSelection').mockReturnValue({
      isCollapsed: true,
      rangeCount: 0,
    } as unknown as Selection)
    doc.dispatchEvent(new MouseEvent('click', { clientX: 30, clientY: 25, bubbles: true }))
    expect(clickIds).toEqual(['t-inline-1'])

    // Click when user has a non-collapsed drag selection -> must NOT open thread panel
    getSelSpy.mockReturnValue({
      isCollapsed: false,
      rangeCount: 1,
    } as unknown as Selection)
    doc.dispatchEvent(new MouseEvent('click', { clientX: 30, clientY: 25, bubbles: true }))
    expect(clickIds).toEqual(['t-inline-1'])
    getSelSpy.mockRestore()
  })

  it('triggers selection prompt pill, clears on collapse, and supports C shortcut', async () => {
    const { host, frame, doc } = makeHostedFrame(
      '<article class="knowledge-preview"><p data-kb-block="p1">甲乙丙丁</p></article>',
    )
    cleanups.push(() => host.remove())

    const selections: AnnotationSelection[] = []
    let clears = 0
    let quickCount = 0

    const textNode = doc.querySelector('p')!.firstChild as Text
    const range = doc.createRange()
    range.setStart(textNode, 1)
    range.setEnd(textNode, 3)
    vi.spyOn(range, 'getClientRects').mockReturnValue([
      {
        left: 30,
        top: 20,
        width: 32,
        height: 18,
        right: 62,
        bottom: 38,
        x: 30,
        y: 20,
        toJSON: () => ({}),
      },
    ] as unknown as DOMRectList)

    let collapsed = false
    const selSpy = vi.spyOn(doc, 'getSelection').mockImplementation(
      () =>
        ({
          rangeCount: collapsed ? 0 : 1,
          isCollapsed: collapsed,
          getRangeAt: () => range,
        }) as unknown as Selection,
    )
    cleanups.push(() => selSpy.mockRestore())

    const layer = attachAnnotationLayer(frame, {
      forceMode: 'overlay',
      onSelection: sel => selections.push(sel),
      onSelectionClear: () => { clears += 1 },
      onQuickComment: () => { quickCount += 1 },
    })
    cleanups.push(() => layer.detach())

    doc.dispatchEvent(new MouseEvent('mouseup', { bubbles: true }))
    await new Promise(resolve => setTimeout(resolve, 60))

    expect(selections).toHaveLength(1)
    expect(selections[0].quote).toBe('乙丙')
    expect(selections[0].rect?.top).toBe(60) // frame.top (40) + 20

    doc.dispatchEvent(new KeyboardEvent('keydown', { key: 'c', bubbles: true }))
    expect(quickCount).toBe(1)

    collapsed = true
    doc.dispatchEvent(new MouseEvent('mouseup', { bubbles: true }))
    await new Promise(resolve => setTimeout(resolve, 60))
    expect(clears).toBe(1)
  })

  it('transitions SelectionCommentPopover from prompt pill to inline bubble and submits', async () => {
    const mode = ref<'hidden' | 'prompt' | 'compose'>('prompt')
    const submitted: string[] = []
    const cancelled = vi.fn()

    mountComponent(() =>
      h(SelectionCommentPopover, {
        mode: mode.value,
        selection: {
          quote: 'CLI 四项新命令端到端',
          rect: { left: 100, top: 80, right: 260, bottom: 100, width: 160, height: 20 },
        },
        onStartCompose: () => { mode.value = 'compose' },
        onSubmit: body => submitted.push(body),
        onCancel: cancelled,
      }),
    )

    await nextTick()
    const commentBtn = document.body.querySelector<HTMLButtonElement>('.selection-pill-btn[aria-label="评论"]')!
    expect(commentBtn).not.toBeNull()
    commentBtn.click()
    await nextTick()

    expect(mode.value).toBe('compose')
    const textarea = document.body.querySelector<HTMLTextAreaElement>('.selection-bubble-input')!
    expect(textarea).not.toBeNull()
    textarea.value = '这里建议加上参数说明'
    textarea.dispatchEvent(new Event('input', { bubbles: true }))
    await nextTick()

    const submitBtn = document.body.querySelector<HTMLButtonElement>('.selection-bubble-submit')!
    expect(submitBtn.disabled).toBe(false)
    submitBtn.click()
    expect(submitted).toEqual(['这里建议加上参数说明'])

    const cancelBtn = document.body.querySelector<HTMLButtonElement>('.selection-bubble-cancel')!
    cancelBtn.click()
    expect(cancelled).toHaveBeenCalledOnce()
  })

  it('renders ThreadHoverPreview comments and emits openPanel on click', async () => {
    const opened: string[] = []
    mountComponent(() =>
      h(ThreadHoverPreview, {
        thread: makeThread(),
        rect: { left: 120, top: 90, right: 200, bottom: 110, width: 80, height: 20 },
        onOpenPanel: id => opened.push(id),
      }),
    )

    await nextTick()
    const card = document.body.querySelector<HTMLElement>('.thread-hover-preview')!
    expect(card).not.toBeNull()
    expect(card.textContent).toContain('Alice')
    expect(card.textContent).toContain('这里需要补充示例说明')
    card.click()
    expect(opened).toEqual(['t-inline-1'])
  })
})
