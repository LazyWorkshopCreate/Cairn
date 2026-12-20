import { createApp, defineComponent, h, nextTick, type App } from 'vue'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { raw } from '../api'
import { resetSharedFetchQueue, withSharedFetchSlot } from './attachmentPreview'
import AttachmentThumbnail from './AttachmentThumbnail.vue'

vi.mock('../api', async original => ({
  ...await original<typeof import('../api')>(),
  raw: vi.fn(),
}))

const desktopMock = vi.hoisted(() => ({
  isDesktopShell: vi.fn(() => false),
  saveExport: vi.fn(async () => undefined),
}))

vi.mock('../platform', async original => ({
  ...await original<typeof import('../platform')>(),
  isDesktopShell: desktopMock.isDesktopShell,
}))
vi.mock('../desktop/bridge', async original => ({
  ...await original<typeof import('../desktop/bridge')>(),
  saveExport: desktopMock.saveExport,
}))

const rawMock = vi.mocked(raw)
const apps: App[] = []

function mount(render: () => ReturnType<typeof h>) {
  const root = document.createElement('div')
  document.body.append(root)
  const app = createApp(defineComponent({ setup: () => render }))
  app.mount(root)
  apps.push(app)
  return root
}

async function flush(ticks = 5) {
  for (let i = 0; i < ticks; i++) {
    await Promise.resolve()
    await nextTick()
  }
}

function thumb(fileName: string, contentType: string, contentPath: string, sizeBytes = 1024) {
  return h(AttachmentThumbnail, { fileName, contentType, contentPath, sizeBytes })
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

describe('AttachmentThumbnail lazy image loading', () => {
  it('fetches raster images, shows the Blob URL, and revokes it on unmount', async () => {
    vi.spyOn(URL, 'createObjectURL').mockReturnValue('blob:thumb-1')
    const revoke = vi.spyOn(URL, 'revokeObjectURL').mockImplementation(() => {})
    rawMock.mockResolvedValue(new Response(new Uint8Array([137, 80, 78, 71]), {
      status: 200,
      headers: { 'Content-Type': 'image/png' },
    }))

    const root = mount(() => thumb('shot.png', 'image/png', '/v1/a/content'))
    await flush()

    expect(rawMock).toHaveBeenCalledTimes(1)
    expect(rawMock.mock.calls[0]![1]?.networkOnly).toBe(true)
    const image = root.querySelector<HTMLImageElement>('img.thumb-image')
    expect(image?.getAttribute('src')).toBe('blob:thumb-1')
    expect(root.querySelector('[data-thumb-state]')?.getAttribute('data-thumb-state')).toBe('image')

    apps.pop()!.unmount()
    expect(revoke).toHaveBeenCalledWith('blob:thumb-1')
  })

  it('never fetches non-image files and renders a semantic format badge', async () => {
    const root = mount(() => thumb('report.pdf', 'application/pdf', '/v1/a/content'))
    await flush()
    expect(rawMock).not.toHaveBeenCalled()
    expect(root.querySelector('img')).toBeNull()
    expect(root.textContent).toContain('PDF')
  })

  it('skips the desktop shell above the 12 MiB limit', async () => {
    desktopMock.isDesktopShell.mockReturnValue(true)
    const root = mount(() => thumb('huge.png', 'image/png', '/v1/a/content', 13 * 1024 * 1024))
    await flush()
    expect(rawMock).not.toHaveBeenCalled()
    expect(root.querySelector('img')).toBeNull()
  })

  it('caps concurrent header fetches AND blob consumption at four', async () => {
    let active = 0
    let peak = 0
    const releases: Array<() => void> = []
    rawMock.mockImplementation(async () => ({
      ok: true,
      blob: () => new Promise<Blob>(resolve => {
        active += 1
        peak = Math.max(peak, active)
        releases.push(() => {
          active -= 1
          resolve(new Blob(['image']))
        })
      }),
    }) as unknown as Response)
    vi.spyOn(URL, 'createObjectURL').mockImplementation(() => `blob:${releases.length}`)
    vi.spyOn(URL, 'revokeObjectURL').mockImplementation(() => {})

    mount(() => h('div', Array.from({ length: 6 }, (_, index) =>
      thumb(`p${index}.png`, 'image/png', `/v1/a/${index}/content`))))
    await flush()
    await flush()
    expect(rawMock).toHaveBeenCalledTimes(4)
    expect(active).toBe(4)
    expect(peak).toBe(4)

    releases.shift()!()
    await flush(3)
    expect(rawMock).toHaveBeenCalledTimes(5)
    expect(peak).toBe(4)

    while (releases.length) {
      releases.shift()!()
      await flush(3)
    }
    expect(rawMock).toHaveBeenCalledTimes(6)
    expect(peak).toBe(4)
  })

  it('keeps active permits until aborted transport work settles, then serves later loads', async () => {
    const releases: Array<() => void> = []
    rawMock.mockImplementation(async () => ({
      ok: true,
      blob: () => new Promise<Blob>(resolve => {
        releases.push(() => resolve(new Blob(['image'])))
      }),
    }) as unknown as Response)
    vi.spyOn(URL, 'createObjectURL').mockReturnValue('blob:new')
    vi.spyOn(URL, 'revokeObjectURL').mockImplementation(() => {})

    const first = mount(() => h('div', Array.from({ length: 6 }, (_, index) =>
      thumb(`a${index}.png`, 'image/png', `/v1/a/${index}/content`))))
    await flush(3)
    expect(rawMock).toHaveBeenCalledTimes(4)
    first.remove()
    apps.pop()!.unmount()
    await flush(3)
    rawMock.mockClear()

    const second = mount(() => thumb('later.png', 'image/png', '/v1/a/later/content'))
    await flush(4)
    // Aborted callers settled, but the four underlying blob reads still hold every permit.
    expect(rawMock).not.toHaveBeenCalled()

    while (releases.length) {
      releases.shift()!()
      await flush(3)
    }
    await vi.waitFor(() => expect(rawMock).toHaveBeenCalledTimes(1))
    expect(second.querySelector('img')?.getAttribute('src')).toBe('blob:new')
  })

  it('rejects an aborted caller immediately without releasing its running permit', async () => {
    resetSharedFetchQueue()
    const controller = new AbortController()
    let started = 0
    let releaseFirst: (() => void) | undefined
    const work = (index: number) => () => {
      started += 1
      if (index === 0) {
        return new Promise<number>(resolve => { releaseFirst = () => resolve(0) })
      }
      return new Promise<number>(resolve => { setTimeout(() => resolve(index), 0) })
    }
    const calls = [0, 1, 2, 3, 4].map(index => withSharedFetchSlot(
      index === 0 ? controller.signal : new AbortController().signal,
      work(index),
    ))
    await flush(2)
    expect(started).toBe(4)
    controller.abort()
    // The aborted caller rejects immediately.
    await expect(calls[0]).rejects.toMatchObject({ name: 'AbortError' })
    await flush(2)
    expect(started).toBe(4)
    // The fifth slot only opens after the first running work truly settles.
    releaseFirst!()
    await vi.waitFor(() => expect(started).toBe(5))
    await Promise.all(calls.slice(1))
  })

  it('immediately rejects an already-aborted signal even while all slots are busy', async () => {
    resetSharedFetchQueue()
    let release: Array<() => void> = []
    for (let index = 0; index < 4; index++) {
      void withSharedFetchSlot(new AbortController().signal, () => new Promise<number>(resolve => {
        release.push(() => resolve(index))
      }))
    }
    await flush(2)
    const aborted = new AbortController()
    aborted.abort()
    let rejected = false
    await withSharedFetchSlot(aborted.signal, () => Promise.resolve(1)).catch(error => {
      rejected = error instanceof DOMException && error.name === 'AbortError'
    })
    expect(rejected).toBe(true)
    for (const done of release) done()
    release = []
    await flush(3)
  })

  it('rejects when the queued work rejects with undefined instead of treating it as success', async () => {
    resetSharedFetchQueue()
    await expect(withSharedFetchSlot(new AbortController().signal, () => Promise.reject(undefined)))
      .rejects.toBeUndefined()
  })
})
