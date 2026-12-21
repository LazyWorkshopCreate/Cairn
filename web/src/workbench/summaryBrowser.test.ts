// @vitest-environment happy-dom
import { createApp, h, nextTick, reactive, ref } from 'vue'
import { afterEach, describe, expect, it, vi } from 'vitest'
import type { FileNode } from '../api'
import SummaryBrowser from './SummaryBrowser.vue'
import type { SummaryNode } from './fileManifest'
import type { KnowledgeBrowser } from './useKnowledgeBrowser'

const mounted: Array<{ unmount: () => void; host: HTMLElement }> = []

afterEach(() => {
  mounted.splice(0).forEach(({ unmount, host }) => { unmount(); host.remove() })
  vi.restoreAllMocks()
})

function row(id: string, name: string, kind: FileNode['kind'] = 1, path = name, description = ''): SummaryNode {
  return {
    id, name, path, kind, parentId: 'root', treeVersion: 1, currentRevisionId: kind === 0 ? null : 'rev-1',
    description, tags: [], isLeaf: kind !== 0, generatedSummary: '',
  }
}

function makeBrowser(filtered: SummaryNode[], extra: Partial<KnowledgeBrowser> = {}): KnowledgeBrowser {
  return reactive({
    mode: 'summary',
    summary: true,
    all: false,
    title: '根目录',
    location: null,
    scopes: [],
    filtered,
    filter: '',
    loading: false,
    failure: '',
    parentFailure: '',
    stale: false,
    hidden: false,
    reveal: 0,
    notice: '',
    enter: vi.fn(),
    parent: vi.fn(),
    showAll: vi.fn(),
    locate: vi.fn(),
    retry: vi.fn(),
    retryParent: vi.fn(),
    clearParentFailure: vi.fn(),
    refresh: vi.fn(),
    ...extra,
  }) as unknown as KnowledgeBrowser
}

function mountSummary(browser: KnowledgeBrowser, init: { column?: boolean; visible?: boolean; selected?: string } = {}) {
  const column = ref(init.column ?? true)
  const visible = ref(init.visible ?? true)
  const selected = ref(init.selected ?? '')
  const host = document.createElement('div')
  document.body.appendChild(host)
  const app = createApp({
    setup() {
      return () => h(SummaryBrowser, {
        browser,
        column: column.value,
        visible: visible.value,
        selected: selected.value,
        compact: false,
        offline: false,
        pending: false,
        canManage: true,
      })
    },
  })
  app.mount(host)
  mounted.push({ unmount: () => app.unmount(), host })
  return { host, column, visible, selected }
}

describe('SummaryBrowser', () => {
  it('keeps concise aria-label names with aria-describedby captions and duplicate paths', async () => {
    const browser = makeBrowser([
      row('d1', 'Docs', 0, 'Docs'),
      row('n1', 'Notes.md', 1, 'A/Notes.md', 'First summary'),
      row('n2', 'Notes.md', 1, 'B/Notes.md', 'Second summary'),
    ], { all: true })
    const { host } = mountSummary(browser)
    await nextTick()

    const buttons = [...host.querySelectorAll<HTMLButtonElement>('.summary-open')]
    expect(buttons[0].getAttribute('aria-label')).toBe('文件夹：Docs')
    expect(buttons[0].getAttribute('aria-describedby')).toBe('summary-desc-d1')
    expect(buttons[0].querySelector('.sr-only')).toBeNull()

    expect(buttons[1].getAttribute('aria-label')).toBe('Notes.md')
    expect(buttons[1].getAttribute('aria-describedby')).toBe('summary-desc-n1 summary-path-n1')
    expect(host.querySelector('#summary-desc-n1')?.textContent).toBe('First summary')
    expect(host.querySelector('#summary-path-n1')?.textContent).toBe('A/Notes.md')
  })

  it('preserves scrollTop when hidden and reveals the selected item when switching from column to inline', async () => {
    const rows = Array.from({ length: 12 }, (_, idx) => row(`f-${idx}`, `File-${idx}.md`))
    const browser = makeBrowser(rows)
    const { host, visible, column } = mountSummary(browser, { column: true, visible: true, selected: 'f-9' })
    await nextTick()

    const list = host.querySelector<HTMLElement>('.summary-rows')!
    Object.defineProperty(list, 'clientHeight', { value: 300, configurable: true })
    list.scrollTop = 180

    visible.value = false
    await nextTick()
    list.scrollTop = 0

    visible.value = true
    await nextTick()
    await nextTick()
    expect(list.scrollTop).toBe(180)

    const target = host.querySelectorAll<HTMLButtonElement>('.summary-open')[9]
    const scrollIntoView = vi.fn()
    target.scrollIntoView = scrollIntoView
    column.value = false
    await nextTick()
    await nextTick()
    await nextTick()
    expect(scrollIntoView).toHaveBeenCalledWith({ block: 'nearest' })
  })

  it('shows parentFailure banner with working retry and close actions', async () => {
    const retryParent = vi.fn()
    const clearParentFailure = vi.fn()
    const browser = makeBrowser([row('f-1', 'Trip.md')], {
      parentFailure: '无法读取父目录',
      retryParent,
      clearParentFailure,
    })
    const { host } = mountSummary(browser)
    await nextTick()

    const banner = host.querySelector<HTMLElement>('.summary-banner[role="alert"]')
    expect(banner?.textContent).toContain('无法读取父目录')
    const buttons = [...banner!.querySelectorAll('button')]
    buttons.find(btn => btn.textContent?.trim() === '重试')!.click()
    buttons.find(btn => btn.textContent?.trim() === '关闭')!.click()
    expect(retryParent).toHaveBeenCalledTimes(1)
    expect(clearParentFailure).toHaveBeenCalledTimes(1)
  })
})
