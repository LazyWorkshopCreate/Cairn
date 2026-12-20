import { createApp, defineComponent, h, nextTick, ref } from 'vue'
import { afterEach, expect, it, vi } from 'vitest'
import { raw } from '../api'
import type { PreviewAttachmentItem } from './attachmentPreview'
import AttachmentPreviewModal from './AttachmentPreviewModal.vue'

vi.mock('../api', async original => ({
  ...await original<typeof import('../api')>(),
  raw: vi.fn(),
}))

vi.mock('../platform', async original => ({
  ...await original<typeof import('../platform')>(),
  isDesktopShell: () => false,
}))
vi.mock('../desktop/bridge', async original => ({
  ...await original<typeof import('../desktop/bridge')>(),
  saveExport: vi.fn(async () => undefined),
  openExternal: vi.fn(async () => undefined),
}))

const rawMock = vi.mocked(raw)
let app: ReturnType<typeof createApp> | undefined

afterEach(() => {
  app?.unmount()
  app = undefined
  document.body.replaceChildren()
  vi.restoreAllMocks()
})

async function settle(ticks = 8) {
  for (let index = 0; index < ticks; index++) {
    await Promise.resolve()
    await nextTick()
    await new Promise(resolve => setTimeout(resolve, 10))
  }
}

function item(): PreviewAttachmentItem {
  return {
    key: 'real', fileName: 'real.png', contentType: 'image/png', sizeBytes: 32, sha256: null,
    previewKind: 'image', previewable: true, contentPath: '/v1/content/real',
    previewPath: null, metadataPath: null, standalonePath: null, groupLabel: null,
    download: async () => undefined,
  }
}

it('uses a real Element Plus dialog to unmount and reload the preview cycle', async () => {
  const created: string[] = []
  const revoked: string[] = []
  vi.spyOn(URL, 'createObjectURL').mockImplementation(() => {
    const url = `blob:real-${created.length + 1}`
    created.push(url)
    return url
  })
  vi.spyOn(URL, 'revokeObjectURL').mockImplementation(url => { revoked.push(String(url)) })
  rawMock.mockImplementation(async () => new Response(new Uint8Array([1, 2]), {
    status: 200, headers: { 'Content-Type': 'image/png' },
  }))
  const trigger = document.createElement('button')
  document.body.append(trigger)
  trigger.focus()
  const visible = ref(true)
  const host = document.createElement('div')
  document.body.append(host)
  app = createApp(defineComponent({
    setup: () => () => h(AttachmentPreviewModal, {
      visible: visible.value, items: [item()], activeKey: 'real',
      'onUpdate:visible': (value: boolean) => { visible.value = value },
    }),
  }))
  app.mount(host)
  await settle()
  expect(document.body.querySelector('.stage-image img')?.getAttribute('src')).toBe('blob:real-1')

  visible.value = false
  await settle(20)
  expect(document.body.querySelector('.stage-image')).toBeNull()
  expect(revoked).toContain('blob:real-1')
  expect(document.activeElement).toBe(trigger)

  visible.value = true
  await settle()
  expect(rawMock).toHaveBeenCalledTimes(2)
  expect(document.body.querySelector('.stage-image img')?.getAttribute('src')).toBe('blob:real-2')
})
