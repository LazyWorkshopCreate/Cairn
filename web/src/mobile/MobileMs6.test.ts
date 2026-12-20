import { createApp, defineComponent, h, nextTick, reactive } from 'vue'
import { readFileSync } from 'node:fs'
import { fileURLToPath } from 'node:url'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

const routeState = reactive({
  name: 'viewer',
  params: {} as Record<string, string>,
  query: { workspaceId: 'ws-1', fileId: 'file-1' } as Record<string, string>,
  fullPath: '/viewer?workspaceId=ws-1&fileId=file-1',
})

vi.mock('vue-router', async importOriginal => {
  const actual = await importOriginal<typeof import('vue-router')>()
  return {
    ...actual,
    useRoute: () => routeState,
  }
})

import { computeFitScale } from '../../../viewer/src/viewerCore'
import AssetViewerHost from '../AssetViewerHost.vue'

function readRepoText(relFromThisFile: string): string {
  return readFileSync(fileURLToPath(new URL(relFromThisFile, import.meta.url)), 'utf8')
}


async function flushUi(rounds = 4) {
  for (let i = 0; i < rounds; i += 1) {
    await nextTick()
    await new Promise(resolve => setTimeout(resolve, 0))
  }
}

describe('MS6 PDF/PPTX/media/viewer mobile adaptation', () => {
  beforeEach(() => {
    routeState.query = { workspaceId: 'ws-1', fileId: 'file-1' }
  })

  afterEach(() => {
    vi.restoreAllMocks()
    document.body.innerHTML = ''
  })

  it('fixes PreviewContentViewer coarse-pointer buttons from 38px/36px to var(--ctrl-btn-icon, 44px)', () => {
    const pcv = readRepoText('../preview/PreviewContentViewer.vue')
    const coarseSection = pcv.match(/@media \(pointer: coarse\) \{[\s\S]*?\n\}/)?.[0] ?? ''
    expect(coarseSection).toContain('var(--ctrl-btn-icon, 44px)')
    expect(coarseSection).not.toContain('38px')
    expect(coarseSection).not.toContain('36px')
  })

  it('computes mobile fit scale cleanly for narrow portrait and landscape PDF slides', () => {
    // Portrait A4 (595pt) inside 320px viewport (280px stage) -> 0.47
    expect(computeFitScale(595, 280)).toBe(0.47)
    // Wide 16:9 PPTX slide (960pt) inside 320px viewport -> 0.29 (>= 0.25 min)
    expect(computeFitScale(960, 280)).toBe(0.29)
    // Extremely wide diagram still clamps cleanly at 0.25
    expect(computeFitScale(4000, 280)).toBe(0.25)
    // Ultra-small asset / huge desktop viewport clamps at 3
    expect(computeFitScale(200, 1200)).toBe(3)
    // Invalid input falls back safely
    expect(computeFitScale(0, 300)).toBe(1.2)
    expect(computeFitScale(Number.NaN, 300)).toBe(1.2)
  })

  it('configures standalone viewer HTML and JS with viewport-fit=cover, 100dvh, safe-area thumb dock, and auto-fit', () => {
    const html = readRepoText('../../../viewer/index.html')
    const js = readRepoText('../../../viewer/src/viewer.js')

    expect(html).toContain('viewport-fit=cover')
    expect(html).toContain('100dvh')
    expect(html).toContain('env(safe-area-inset-bottom')
    expect(html).toContain('id="fit"')
    expect(html).toContain('min-height: 44px;')
    expect(html).not.toMatch(/canvas\s*\{[^}]*max-width:\s*100%/)

    expect(js).toContain('computeFitScale')
    expect(js).toContain('applyFitScale')
    expect(js).toContain("document.getElementById('fit')")
  })

  it('defines compact Kind-4 asset card rules and adapts AssetViewerHost for compact viewports', async () => {
    const workbench = readRepoText('../WorkbenchView.vue')
    const mobileCss = readRepoText('./mobile.css')
    const hostSrc = readRepoText('../AssetViewerHost.vue')

    expect(workbench).toContain('empty-state asset-detail-card')
    expect(workbench).toContain('asset-detail-actions')
    expect(workbench).toContain('asset-media-player')
    expect(workbench).toContain('asset-download-link')
    expect(mobileCss).toMatch(/\.asset-detail-actions\s+\.primary-button[\s\S]*?min-height:\s*var\(--tap-primary\)/)
    expect(mobileCss).toMatch(/\.asset-download-link[\s\S]*?min-height:\s*var\(--tap-min\)/)
    expect(hostSrc).toContain('100dvh')
    expect(hostSrc).toContain('env(safe-area-inset-bottom')

    vi.spyOn(globalThis, 'fetch').mockImplementation(async () =>
      new Response('%PDF-1.7', { headers: { 'Content-Type': 'application/pdf' } }))
    const mount = document.createElement('div')
    document.body.appendChild(mount)
    const app = createApp(defineComponent({ setup: () => () => h(AssetViewerHost) }))
    app.mount(mount)
    await flushUi()

    expect(mount.querySelector('h1')?.textContent).toContain('PDF')
    expect(mount.querySelector('iframe')?.getAttribute('src')).toBe('/_viewer/pdf/')
    app.unmount()
  })
})
