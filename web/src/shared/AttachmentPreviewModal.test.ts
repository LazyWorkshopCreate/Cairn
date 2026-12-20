import { createApp, defineComponent, h, nextTick, ref, type App } from 'vue'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { api, ApiError, raw } from '../api'
import type { PreviewAttachmentItem } from './attachmentPreview'
import { resetSharedFetchQueue } from './attachmentPreview'
import AttachmentPreviewModal from './AttachmentPreviewModal.vue'

vi.mock('../api', async original => ({
  ...await original<typeof import('../api')>(),
  api: vi.fn(),
  raw: vi.fn(),
}))

const desktopMock = vi.hoisted(() => ({
  isDesktopShell: vi.fn(() => false),
  saveExport: vi.fn(async () => undefined),
  openExternal: vi.fn(async () => undefined),
}))

vi.mock('../platform', async original => ({
  ...await original<typeof import('../platform')>(),
  isDesktopShell: desktopMock.isDesktopShell,
}))
vi.mock('../desktop/bridge', async original => ({
  ...await original<typeof import('../desktop/bridge')>(),
  saveExport: desktopMock.saveExport,
  openExternal: desktopMock.openExternal,
}))

vi.mock('element-plus', async () => {
  const { defineComponent, h, watch } = await import('vue')
  return {
    ElDialog: defineComponent({
      name: 'ElDialog',
      inheritAttrs: false,
      props: { modelValue: { type: Boolean, default: true }, title: { type: String, default: '' } },
      emits: ['closed'],
      setup(props, { slots, attrs, emit }) {
        watch(() => props.modelValue, value => {
          if (!value) queueMicrotask(() => emit('closed'))
        })
        return () => props.modelValue
          ? h('section', { role: 'dialog', 'aria-label': props.title, class: ['el-dialog', attrs.class] },
            [slots.default?.()])
          : null
      },
    }),
  }
})

const rawMock = vi.mocked(raw)
const apiMock = vi.mocked(api)
const apps: App[] = []

function mount(render: () => ReturnType<typeof h>) {
  const root = document.createElement('div')
  document.body.append(root)
  const app = createApp(defineComponent({ setup: () => render }))
  app.mount(root)
  apps.push(app)
  return root
}

async function flush(ticks = 6) {
  for (let i = 0; i < ticks; i++) {
    await Promise.resolve()
    await nextTick()
  }
}

function makeItem(overrides: Partial<PreviewAttachmentItem> & { key: string }): PreviewAttachmentItem {
  return {
    fileName: overrides.key + '.bin',
    contentType: 'application/octet-stream',
    sizeBytes: 1024,
    sha256: null,
    previewKind: 'none',
    previewable: false,
    contentPath: '/v1/content/' + overrides.key,
    previewPath: null,
    metadataPath: null,
    standalonePath: null,
    groupLabel: null,
    download: async () => undefined,
    ...overrides,
  }
}

beforeEach(() => {
  rawMock.mockReset()
  desktopMock.isDesktopShell.mockReturnValue(false)
  resetSharedFetchQueue()
  vi.stubGlobal('IntersectionObserver', undefined)
})

afterEach(() => {
  for (const app of apps.splice(0)) app.unmount()
  document.body.replaceChildren()
  vi.unstubAllGlobals()
  vi.restoreAllMocks()
})

describe('AttachmentPreviewModal', () => {
  it('switches image attachments, revoking superseded Blob URLs', async () => {
    const created: string[] = []
    const revoked: string[] = []
    vi.spyOn(URL, 'createObjectURL').mockImplementation(() => {
      const url = `blob:image-${created.length + 1}`
      created.push(url)
      return url
    })
    vi.spyOn(URL, 'revokeObjectURL').mockImplementation(url => { revoked.push(String(url)) })
    rawMock.mockImplementation(async path => new Response(new Uint8Array([1, 2, 3]), {
      status: 200,
      headers: { 'Content-Type': path.includes('b') ? 'image/jpeg' : 'image/png' },
    }))

    const items = [
      makeItem({ key: 'a', previewKind: 'image', previewable: true, fileName: 'a.png', contentType: 'image/png' }),
      makeItem({ key: 'b', previewKind: 'image', previewable: true, fileName: 'b.jpg', contentType: 'image/jpeg' }),
    ]
    const activeKey = ref('a')
    const root = mount(() => h(AttachmentPreviewModal, {
      visible: true,
      items,
      activeKey: activeKey.value,
      'onUpdate:activeKey': (key: string) => { activeKey.value = key },
    }))
    await flush()

    expect(root.querySelector<HTMLImageElement>('.stage-image img')?.getAttribute('src')).toBe('blob:image-1')
    root.querySelector<HTMLButtonElement>('[data-key="b"]')!.click()
    await flush()

    expect(root.querySelector<HTMLImageElement>('.stage-image img')?.getAttribute('src')).toBe('blob:image-2')
    expect(revoked).toContain('blob:image-1')
    expect(activeKey.value).toBe('b')
  })

  it('drops stale responses when switching before the first image resolves', async () => {
    const release: Array<() => void> = []
    rawMock.mockImplementation(() => new Promise<Response>(resolve => {
      release.push(() => resolve(new Response(new Uint8Array([1]), {
        status: 200,
        headers: { 'Content-Type': 'image/png' },
      })))
    }))
    vi.spyOn(URL, 'createObjectURL').mockImplementation(() => 'blob:latest')
    const revoke = vi.spyOn(URL, 'revokeObjectURL').mockImplementation(() => {})

    const activeKey = ref('a')
    const items = [
      makeItem({ key: 'a', previewKind: 'image', previewable: true, contentType: 'image/png' }),
      makeItem({ key: 'b', previewKind: 'image', previewable: true, contentType: 'image/png' }),
    ]
    const root = mount(() => h(AttachmentPreviewModal, {
      visible: true,
      items,
      activeKey: activeKey.value,
      'onUpdate:activeKey': (key: string) => { activeKey.value = key },
    }))
    await flush(2)
    root.querySelector<HTMLButtonElement>('[data-key="b"]')!.click()
    await flush(2)

    // Resolve the superseded request first, then the active one.
    release.shift()!()
    await flush()
    expect(root.querySelector('.stage-image img')).toBeNull()
    release.shift()!()
    await flush()
    expect(root.querySelector<HTMLImageElement>('.stage-image img')?.getAttribute('src')).toBe('blob:latest')
    expect(revoke).not.toHaveBeenCalledWith('blob:latest')
  })

  it('isolates Escape from outer handlers and restores focus to the trigger', async () => {
    const outer = vi.fn()
    const visible = ref(true)
    const trigger = document.createElement('button')
    document.body.append(trigger)
    trigger.focus()
    const onOuter = (event: KeyboardEvent) => {
      if (event.key === 'Escape') outer()
    }
    document.addEventListener('keydown', onOuter)

    const items = [makeItem({ key: 'one' })]
    mount(() => h(AttachmentPreviewModal, {
      visible: visible.value,
      items,
      activeKey: 'one',
      'onUpdate:visible': (value: boolean) => { visible.value = value },
    }))
    await flush()

    window.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }))
    await flush()

    expect(visible.value).toBe(false)
    expect(outer).not.toHaveBeenCalled()
    expect(document.activeElement).toBe(trigger)
    document.removeEventListener('keydown', onOuter)
  })

  it('switches between group and all scopes and exposes group labels only in all mode', async () => {
    const activeKey = ref('a')
    const items = [makeItem({ key: 'a', previewKind: 'text', previewable: true, previewPath: '/v1/preview/a', groupLabel: '任务附件' })]
    const allItems = [
      ...items,
      makeItem({ key: 'b', previewKind: 'text', previewable: true, previewPath: '/v1/preview/b', groupLabel: '动态 v3' }),
    ]
    rawMock.mockImplementation(async () => new Response('hello text', { status: 200 }))

    const root = mount(() => h(AttachmentPreviewModal, {
      visible: true,
      items,
      allItems,
      activeKey: activeKey.value,
      'onUpdate:activeKey': (key: string) => { activeKey.value = key },
    }))
    await flush()

    expect(root.querySelectorAll('[role="tab"]')).toHaveLength(1)
    expect(root.querySelector('.tab-group')).toBeNull()

    const scopeButtons = Array.from(root.querySelectorAll<HTMLButtonElement>('.scope-btn'))
    expect(scopeButtons.map(button => button.textContent?.trim())).toEqual(['本组 (1)', '全部 (2)'])
    scopeButtons[1]!.click()
    await flush()

    expect(root.querySelectorAll('[role="tab"]')).toHaveLength(2)
    expect(root.textContent).toContain('动态 v3')
    root.querySelector<HTMLButtonElement>('[data-key="b"]')!.click()
    await flush()
    expect(activeKey.value).toBe('b')
    expect(root.querySelector('.stage-text')?.textContent).toContain('hello text')
  })

  it('renders text wrapping/copy and the safe none card download', async () => {
    const writeText = vi.fn(async () => undefined)
    Object.defineProperty(navigator, 'clipboard', { value: { writeText }, configurable: true })
    rawMock.mockImplementation(async () => new Response('line 1\nline 2', { status: 200 }))
    const download = vi.fn(async () => undefined)

    const items = [
      makeItem({ key: 'text', previewKind: 'text', previewable: true, previewPath: '/v1/preview/t', fileName: 'notes.txt', contentType: 'text/plain' }),
      makeItem({
        key: 'none', previewKind: 'none', previewable: false, fileName: 'report.pdf',
        contentType: 'application/pdf', sizeBytes: 2048, sha256: 'f'.repeat(64), download,
      }),
    ]
    const activeKey = ref('text')
    const root = mount(() => h(AttachmentPreviewModal, {
      visible: true,
      items,
      activeKey: activeKey.value,
      'onUpdate:activeKey': (key: string) => { activeKey.value = key },
    }))
    await flush()

    expect(root.querySelector('.stage-text')?.classList.contains('is-wrapped')).toBe(true)
    Array.from(root.querySelectorAll<HTMLButtonElement>('button'))
      .find(button => button.textContent?.trim() === '关闭自动换行')!.click()
    await flush()
    expect(root.querySelector('.stage-text')?.classList.contains('is-wrapped')).toBe(false)

    Array.from(root.querySelectorAll<HTMLButtonElement>('button'))
      .find(button => button.textContent?.trim() === '复制内容')!.click()
    await flush()
    expect(writeText).toHaveBeenCalledWith('line 1\nline 2')

    root.querySelector<HTMLButtonElement>('[data-key="none"]')!.click()
    await flush()
    expect(root.textContent).toContain('report.pdf')
    expect(root.textContent).toContain('application/pdf')
    Array.from(root.querySelectorAll<HTMLButtonElement>('button'))
      .find(button => button.textContent?.trim() === '下载附件')!.click()
    await flush()
    expect(download).toHaveBeenCalledTimes(1)
  })

  it('shows the new-tab escape only for items with a standalone path', async () => {
    const withPath = makeItem({ key: 'task', standalonePath: '/tasks/p1/attachments/att-1' })
    const without = makeItem({ key: 'ticket' })
    const activeKey = ref('task')
    const root = mount(() => h(AttachmentPreviewModal, {
      visible: true,
      items: [withPath, without],
      activeKey: activeKey.value,
      'onUpdate:activeKey': (key: string) => { activeKey.value = key },
    }))
    await flush()
    expect(root.querySelector<HTMLAnchorElement>('a.newtab')?.getAttribute('href')).toBe('/tasks/p1/attachments/att-1')

    root.querySelector<HTMLButtonElement>('[data-key="ticket"]')!.click()
    await flush()
    expect(root.querySelector('a.newtab')).toBeNull()
  })

  it('unmounts the stage on close, revokes Blob URLs, and reloads fresh on reopen', async () => {
    const created: string[] = []
    const revoked: string[] = []
    vi.spyOn(URL, 'createObjectURL').mockImplementation(() => {
      const url = `blob:cycle-${created.length + 1}`
      created.push(url)
      return url
    })
    vi.spyOn(URL, 'revokeObjectURL').mockImplementation(url => { revoked.push(String(url)) })
    rawMock.mockImplementation(async () => new Response(new Uint8Array([1]), {
      status: 200, headers: { 'Content-Type': 'image/png' },
    }))
    const visible = ref(true)
    const items = [makeItem({ key: 'img', previewKind: 'image', previewable: true, contentType: 'image/png' })]
    const root = mount(() => h(AttachmentPreviewModal, {
      visible: visible.value,
      items,
      activeKey: 'img',
      'onUpdate:visible': (value: boolean) => { visible.value = value },
    }))
    await flush()
    expect(root.querySelector('.stage-image img')?.getAttribute('src')).toBe('blob:cycle-1')

    visible.value = false
    await flush()
    expect(root.querySelector('.stage-image')).toBeNull()
    expect(revoked).toContain('blob:cycle-1')

    visible.value = true
    await flush()
    expect(rawMock).toHaveBeenCalledTimes(2)
    expect(root.querySelector('.stage-image img')?.getAttribute('src')).toBe('blob:cycle-2')
  })

  it('forwards Escape from a same-origin sandbox iframe and restores trigger focus', async () => {
    rawMock.mockImplementation(async () => new Response('<html><body><p>frame</p></body></html>', { status: 200 }))
    const visible = ref(true)
    const outer = vi.fn()
    const onOuter = (event: KeyboardEvent) => { if (event.key === 'Escape') outer() }
    document.addEventListener('keydown', onOuter)
    const trigger = document.createElement('button')
    document.body.append(trigger)
    trigger.focus()
    const items = [makeItem({
      key: 'html', previewKind: 'html_sandbox', previewable: true,
      contentType: 'text/html', previewPath: '/v1/preview/html',
    })]
    mount(() => h(AttachmentPreviewModal, {
      visible: visible.value,
      items,
      activeKey: 'html',
      'onUpdate:visible': (value: boolean) => { visible.value = value },
    }))
    await flush()
    const iframe = document.querySelector<HTMLIFrameElement>('iframe.sandbox-frame')!
    iframe.dispatchEvent(new Event('load'))
    const frameDocument = iframe.contentDocument!
    const ctrlEscape = new KeyboardEvent('keydown', {
      key: 'Escape', ctrlKey: true, bubbles: true, cancelable: true,
    })
    frameDocument.dispatchEvent(ctrlEscape)
    expect(visible.value).toBe(true)
    const escape = new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true })
    frameDocument.dispatchEvent(escape)

    expect(visible.value).toBe(false)
    expect(escape.defaultPrevented).toBe(true)
    expect(outer).not.toHaveBeenCalled()
    await flush()
    expect(document.activeElement).toBe(trigger)
    document.removeEventListener('keydown', onOuter)
  })

  it('prevents default for handled shortcuts while ignoring inputs and modifier chords', async () => {
    rawMock.mockImplementation(async () => new Response(new Uint8Array([1]), {
      status: 200, headers: { 'Content-Type': 'image/png' },
    }))
    vi.spyOn(URL, 'createObjectURL').mockReturnValue('blob:key')
    vi.spyOn(URL, 'revokeObjectURL').mockImplementation(() => {})
    const activeKey = ref('a')
    const items = [
      makeItem({ key: 'a', previewKind: 'image', previewable: true, contentType: 'image/png' }),
      makeItem({ key: 'b', previewKind: 'image', previewable: true, contentType: 'image/png' }),
    ]
    mount(() => h(AttachmentPreviewModal, {
      visible: true, items, activeKey: activeKey.value,
      'onUpdate:activeKey': (key: string) => { activeKey.value = key },
    }))
    await flush()
    const right = new KeyboardEvent('keydown', { key: 'ArrowRight', bubbles: true, cancelable: true })
    window.dispatchEvent(right)
    await flush()
    expect(right.defaultPrevented).toBe(true)
    expect(activeKey.value).toBe('b')

    const input = document.createElement('input')
    document.body.append(input)
    const typing = new KeyboardEvent('keydown', { key: 'ArrowLeft', bubbles: true, cancelable: true })
    input.dispatchEvent(typing)
    expect(typing.defaultPrevented).toBe(false)

    const before = activeKey.value
    const chord = new KeyboardEvent('keydown', { key: 'ArrowLeft', ctrlKey: true, bubbles: true, cancelable: true })
    window.dispatchEvent(chord)
    expect(chord.defaultPrevented).toBe(false)
    expect(activeKey.value).toBe(before)
  })

  it('rechecks metadata before publishing a load that completed while the tab was returning', async () => {
    let release: (() => void) | undefined
    rawMock.mockImplementation(async () => new Promise<Response>(resolve => {
      release = () => resolve(new Response(new Blob(['image']), {
        status: 200, headers: { 'Content-Type': 'image/png' },
      }))
    }))
    apiMock.mockRejectedValue(new ApiError(403, 'restricted_content'))
    vi.spyOn(URL, 'createObjectURL').mockReturnValue('blob:leak')
    vi.spyOn(URL, 'revokeObjectURL').mockImplementation(() => {})
    const items = [makeItem({
      key: 'gated', previewKind: 'image', previewable: true, contentType: 'image/png',
      metadataPath: '/v1/projects/p/tasks/attachments/gated',
    })]
    mount(() => h(AttachmentPreviewModal, { visible: true, items, activeKey: 'gated' }))
    await flush(2)
    document.dispatchEvent(new Event('visibilitychange'))
    release!()
    await flush(5)
    expect(document.body.querySelector('.stage-image img')).toBeNull()
    expect(document.body.textContent).toContain('附件不可用或已失去访问权限。')
  })

  it('runs a second visibility metadata check before publishing the first load', async () => {
    let releaseBlob: (() => void) | undefined
    rawMock.mockImplementation(async () => new Promise<Response>(resolve => {
      releaseBlob = () => resolve(new Response(new Blob(['image']), {
        status: 200, headers: { 'Content-Type': 'image/png' },
      }))
    }))
    const checks: Array<{ resolve: () => void; reject: (error: unknown) => void }> = []
    apiMock.mockImplementation(() => new Promise((resolve, reject) => {
      checks.push({ resolve: () => resolve(undefined), reject })
    }))
    const createObjectUrl = vi.spyOn(URL, 'createObjectURL').mockReturnValue('blob:should-not-publish')
    vi.spyOn(URL, 'revokeObjectURL').mockImplementation(() => {})
    const items = [makeItem({
      key: 'race', previewKind: 'image', previewable: true, contentType: 'image/png',
      metadataPath: '/v1/projects/p/tasks/attachments/race',
    })]
    mount(() => h(AttachmentPreviewModal, { visible: true, items, activeKey: 'race' }))
    await flush(2)
    document.dispatchEvent(new Event('visibilitychange'))
    releaseBlob!()
    await flush(3)
    expect(checks).toHaveLength(1)
    document.dispatchEvent(new Event('visibilitychange'))
    checks[0]!.resolve()
    await flush(3)
    expect(checks).toHaveLength(2)
    checks[1]!.reject(new ApiError(403, 'restricted_content'))
    await flush(5)
    expect(createObjectUrl).not.toHaveBeenCalled()
    expect(document.body.querySelector('.stage-image img')).toBeNull()
    expect(document.body.textContent).toContain('附件不可用或已失去访问权限。')
  })

  it('never creates a Blob URL when unmounted during the final visibility await', async () => {
    rawMock.mockImplementation(async () => new Response(new Blob(['image']), {
      status: 200, headers: { 'Content-Type': 'image/png' },
    }))
    let resolveCheck: (() => void) | undefined
    apiMock.mockImplementation(() => new Promise(resolve => { resolveCheck = () => resolve(undefined) }))
    const createObjectUrl = vi.spyOn(URL, 'createObjectURL').mockReturnValue('blob:leak')
    const revoke = vi.spyOn(URL, 'revokeObjectURL').mockImplementation(() => {})
    const items = [makeItem({
      key: 'unmount', previewKind: 'image', previewable: true, contentType: 'image/png',
      metadataPath: '/v1/projects/p/tasks/attachments/unmount',
    })]
    mount(() => h(AttachmentPreviewModal, { visible: true, items, activeKey: 'unmount' }))
    await flush(2)
    document.dispatchEvent(new Event('visibilitychange'))
    await flush(3)
    apps.pop()!.unmount()
    resolveCheck!()
    await flush(4)
    expect(createObjectUrl).not.toHaveBeenCalled()
    expect(revoke).not.toHaveBeenCalled()
  })
})
