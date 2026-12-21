import { createApp, h, nextTick, ref, type App } from 'vue'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { api, raw } from '../api'
import { openExternal } from '../desktop/bridge'
import { layoutState } from '../mobile/layout'
import SiteWorkspace from './SiteWorkspace.vue'
import type { Site } from './siteReleases'

vi.mock('../api', async original => ({
  ...await original<typeof import('../api')>(), api: vi.fn(), raw: vi.fn(),
}))
vi.mock('../desktop/bridge', async original => ({
  ...await original<typeof import('../desktop/bridge')>(), openExternal: vi.fn(),
}))
vi.mock('../desktop/session', () => ({
  sessionStatus: async () => ({ server: 'https://cairn.example.test' }),
}))
vi.mock('../dialog', () => ({ confirmAction: vi.fn(async () => true) }))

const site: Site = {
  id: 'site', title: 'Guide', description: '', tags: [], metadataVersion: 1,
  role: 4, isPublic: true, publicLinksOnly: false, currentReleaseId: 'current',
}
const releases = ['current', 'older'].map(id => ({ id, createdAt: '2026-12-01', fileCount: 3 }))
const originalLevel = layoutState.level
let app: App
let host: HTMLElement

beforeEach(() => {
  layoutState.level = 'wide'
  host = document.createElement('div')
  document.body.append(host)
  vi.mocked(raw).mockImplementation(async path => {
    if (path === '/v1/projects/tree') return Response.json({ nodes: [] })
    if (path.endsWith('/restore')) return new Response(null, { status: 412 })
    throw new Error('Unexpected request')
  })
  vi.mocked(api).mockImplementation(async path => {
    if (path === '/v1/sites/site/releases') return releases
    if (path === '/v1/sites/site/visit') return { url: '/s/site/' }
    if (path === '/v1/sites/site/preview') return { url: 'about:blank#current', releaseId: 'current' }
    if (path.endsWith('/older/preview')) return { url: 'about:blank#older', releaseId: 'older' }
    throw new Error('Unexpected request')
  })
})

afterEach(() => {
  app.unmount()
  host.remove()
  layoutState.level = originalLevel
  vi.unstubAllGlobals()
  vi.resetAllMocks()
})

async function mount(current = site) {
  app = createApp(SiteWorkspace, { site: current, reloading: false, pagePath: '' })
  app.mount(host)
  await vi.waitFor(() => expect(host.querySelectorAll('.version-entry')).toHaveLength(2))
}

it('uses the system browser for a desktop visit and never embeds a site or issues a browser preview cookie', async () => {
  vi.stubGlobal('__CAIRN_DESKTOP__', true)
  await mount()
  const open = host.querySelector<HTMLButtonElement>('.preview-label button')!
  open.click()
  await vi.waitFor(() => expect(openExternal).toHaveBeenCalledWith('https://cairn.example.test/s/site/'))
  host.querySelectorAll<HTMLButtonElement>('.version-entry')[1]!.click()
  await nextTick()
  expect(host.textContent).toContain('请在已配对的网页端选择 v1')
  open.click()
  await vi.waitFor(() => expect(openExternal).toHaveBeenCalledWith('https://cairn.example.test/sites/site'))
  expect(vi.mocked(api).mock.calls.map(([path]) => path)).toEqual(['/v1/sites/site/releases', '/v1/sites/site/visit'])
  expect(host.querySelector('iframe')).toBeNull()
})

it('keeps the previous publication marker and offers a reload after a concurrent release', async () => {
  await mount()
  host.querySelectorAll<HTMLButtonElement>('.version-entry')[1]!.click()
  await nextTick()
  host.querySelector<HTMLButtonElement>('.past-actions button:last-child')!.click()
  await vi.waitFor(() => expect(host.querySelector('[role=alert]')?.textContent).toContain('当前发布版本已变更'))
  expect(host.querySelector('.version-entry')?.textContent).toContain('当前发布')
  expect(host.querySelector('.result')).toBeNull()
  expect(host.querySelector<HTMLButtonElement>('[role=alert] button')?.disabled).toBe(false)
})

it('does not offer uploads or rollback to a read-only site', async () => {
  await mount({ ...site, role: 1 })
  host.querySelectorAll<HTMLButtonElement>('.version-entry')[1]!.click()
  await nextTick()
  expect(host.textContent).not.toContain('上传与发布')
  expect(host.textContent).not.toContain('回滚到')
  expect(host.textContent).toContain('返回当前')
})

it('reloads release records when refreshVersion increments even if currentReleaseId is unchanged', async () => {
  const version = ref(0)
  app = createApp({
    setup: () => () => h(SiteWorkspace, { site, reloading: false, pagePath: '', refreshVersion: version.value }),
  })
  app.mount(host)
  await vi.waitFor(() => expect(host.querySelectorAll('.version-entry')).toHaveLength(2))
  const before = vi.mocked(api).mock.calls.filter(([path]) => path === '/v1/sites/site/releases').length
  version.value = 1
  await vi.waitFor(() => {
    expect(vi.mocked(api).mock.calls.filter(([path]) => path === '/v1/sites/site/releases').length).toBe(before + 1)
  })
})
