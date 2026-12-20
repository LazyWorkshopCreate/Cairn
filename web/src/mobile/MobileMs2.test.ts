import { createApp, defineComponent, h, nextTick, ref } from 'vue'
import { readFileSync } from 'node:fs'
import { fileURLToPath } from 'node:url'
import { afterEach, describe, expect, it, vi } from 'vitest'
import DiscussionPanel from '../DiscussionPanel.vue'
import MobileSelectionBar from './MobileSelectionBar.vue'

function jsonResponse(data: unknown, status = 200): Response {
  return new Response(JSON.stringify(data), {
    status,
    headers: { 'Content-Type': 'application/json' },
  })
}

function readLocalCss(relPath: string): string {
  return readFileSync(fileURLToPath(new URL(relPath, import.meta.url)), 'utf8')
}

describe('MS2 mobile selection bar and expandable half-height discussion sheet', () => {
  afterEach(() => {
    vi.restoreAllMocks()
    document.body.innerHTML = ''
    document.body.style.overflow = ''
  })

  it('uses display: contents on compact .discussion-drawer so top reading area stays visible behind BottomSheet', () => {
    const mobileCss = readLocalCss('./mobile.css')
    expect(mobileCss).toMatch(/\.discussion-drawer\s*\{\s*display:\s*contents;\s*\}/)
  })

  it('renders MobileSelectionBar with quote preview and annotate/dismiss actions', async () => {
    const events: string[] = []
    const mount = document.createElement('div')
    document.body.appendChild(mount)
    const app = createApp(
      defineComponent({
        setup() {
          return () =>
            h(MobileSelectionBar, {
              quote: '移动端选区批注示例文字',
              onAnnotate: () => events.push('annotate'),
              onDismiss: () => events.push('dismiss'),
            })
        },
      }),
    )
    app.mount(mount)
    await nextTick()

    expect(mount.textContent).toContain('移动端选区批注示例文字')
    mount.querySelector<HTMLButtonElement>('.mobile-selection-annotate')?.click()
    mount.querySelector<HTMLButtonElement>('.mobile-selection-dismiss')?.click()
    expect(events).toEqual(['annotate', 'dismiss'])
    app.unmount()
  })

  it('mounts compact DiscussionPanel inside half-height expandable BottomSheet with thread stepper', async () => {
    const scrollIntoViewMock = vi.fn()
    Object.defineProperty(HTMLElement.prototype, 'scrollIntoView', {
      configurable: true,
      value: scrollIntoViewMock,
    })

    vi.spyOn(globalThis, 'fetch').mockImplementation(async () =>
      jsonResponse({
        items: [
          {
            id: 't1',
            state: 'open',
            anchorState: 'anchored',
            anchorKind: 1,
            sourceRevisionId: 'rev-1',
            version: 1,
            createdAt: '2026-11-15T10:00:00Z',
            lastActivityAt: '2026-11-15T10:05:00Z',
            resolvedStart: 0,
            resolvedEnd: 4,
            resolvedBlockStart: 0,
            resolvedBlockKey: 'p1',
            quoteExcerpt: '第一段引文',
            commentCount: 1,
            comments: [
              {
                id: 'c1',
                authorDisplayName: 'Alice',
                isOwn: true,
                body: '请确认表述',
                deleted: false,
                createdAt: '2026-11-15T10:05:00Z',
                version: 1,
              },
            ],
            anchor: null,
          },
          {
            id: 't2',
            state: 'open',
            anchorState: 'orphaned',
            anchorKind: 1,
            sourceRevisionId: 'rev-1',
            version: 1,
            createdAt: '2026-11-15T10:01:00Z',
            lastActivityAt: '2026-11-15T10:06:00Z',
            resolvedStart: null,
            resolvedEnd: null,
            resolvedBlockStart: null,
            resolvedBlockKey: null,
            quoteExcerpt: '失效引文',
            commentCount: 1,
            comments: [
              {
                id: 'c2',
                authorDisplayName: 'Bob',
                isOwn: false,
                body: '需重新定位',
                deleted: false,
                createdAt: '2026-11-15T10:06:00Z',
                version: 1,
              },
            ],
            anchor: null,
          },
        ],
        unresolvedCount: 2,
        orphanedCount: 1,
        partial: false,
      }),
    )

    const activeThreadId = ref<string | null>('t1')
    const closed = ref(false)
    const mount = document.createElement('div')
    document.body.appendChild(mount)
    const app = createApp(
      defineComponent({
        setup() {
          return () =>
            h(DiscussionPanel, {
              workspaceId: 'ws-1',
              nodeId: 'node-1',
              revision: 'rev-1',
              compact: true,
              canModerate: true,
              offline: false,
              pendingSelection: null,
              activeThreadId: activeThreadId.value,
              onActivate: (id: string) => {
                activeThreadId.value = id
              },
              onClose: () => {
                closed.value = true
              },
            })
        },
      }),
    )
    app.mount(mount)
    await nextTick()
    await new Promise(resolve => setTimeout(resolve, 30))
    await nextTick()

    const sheet = document.body.querySelector<HTMLElement>('.mobile-sheet')
    expect(sheet).not.toBeNull()
    expect(sheet?.classList.contains('is-half')).toBe(true)
    expect(sheet?.querySelector('.discussion-stepper-count')?.textContent).toBe('1 / 2')
    expect(sheet?.textContent).toContain('原文已改动')

    const nextBtn = sheet?.querySelector<HTMLButtonElement>('button[aria-label="下一条讨论"]')
    nextBtn?.click()
    await nextTick()
    expect(activeThreadId.value).toBe('t2')
    expect(sheet?.querySelector('.discussion-stepper-count')?.textContent).toBe('2 / 2')

    const expandBtn = sheet?.querySelector<HTMLButtonElement>('.mobile-sheet-expand')
    expandBtn?.click()
    await nextTick()
    expect(sheet?.classList.contains('is-full')).toBe(true)

    const closeBtn = sheet?.querySelector<HTMLButtonElement>('.mobile-sheet-close')
    closeBtn?.click()
    expect(closed.value).toBe(true)

    app.unmount()
  })
})
