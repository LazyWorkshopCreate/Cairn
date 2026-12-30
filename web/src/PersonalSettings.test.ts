import { createApp, h, nextTick, ref, type App } from 'vue'
import { afterEach, expect, it, vi } from 'vitest'
import { api } from './api'
import { confirmAction } from './dialog'
import { updateDesktopConnectivity } from './desktop/bridge'
import { layoutState } from './mobile/layout'
import PersonalSettings from './PersonalSettings.vue'

vi.mock('./api', async original => ({ ...await original<typeof import('./api')>(), api: vi.fn() }))
vi.mock('./dialog', () => ({ confirmAction: vi.fn() }))
const request = vi.mocked(api)
const confirm = vi.mocked(confirmAction)
const apps: App[] = []
const initialLayout = layoutState.level

afterEach(() => {
  apps.splice(0).forEach(app => app.unmount())
  document.body.replaceChildren()
  vi.unstubAllGlobals()
  layoutState.level = initialLayout
  updateDesktopConnectivity('online')
  vi.resetAllMocks()
})

function mount(hostManaged = false, sessions: unknown[] = [], collapsed = ref(false)) {
  const initial = { enabled: false, effectiveLanListening: hostManaged, effectiveLanHttpEnabled: false,
    restartRequired: false, hostManaged }
  request.mockImplementation(async (path, options) => {
    if (path.endsWith('/config')) return { canonicalOrigin: 'http://127.0.0.1:18760' }
    if (path.endsWith('/web-sessions')) return sessions
    if (path === '/v1/shares' || path.endsWith('/devices')) return []
    if (path.startsWith('/v1/agent-rule-templates?')) return { items: [], canManage: true, pageSize: 20, total: 0 }
    return options?.method === 'PUT' ? { ...initial, enabled: true, restartRequired: true } : initial
  })
  const root = document.createElement('div')
  document.body.append(root)
  const app = createApp({ render: () => h(PersonalSettings, { railCollapsed: collapsed.value }) })
  app.mount(root)
  apps.push(app)
  return root
}

it('moves a single tablist in and out of the rail without resetting the pairing draft', async () => {
  const rail = document.createElement('div')
  rail.id = 'module-navigation'
  document.body.append(rail)
  const collapsed = ref(false)
  layoutState.level = 'wide'
  const root = mount(false, [], collapsed)
  await vi.waitFor(() => expect(root.querySelector('#pairing-name')).not.toBeNull())
  const name = root.querySelector<HTMLInputElement>('#pairing-name')!
  name.value = '平板'
  name.dispatchEvent(new Event('input'))
  const tabs = rail.querySelectorAll<HTMLButtonElement>('[role=tab]')
  expect(Array.from(tabs, button => button.textContent)).toEqual([
    '连接与配对', '登录与认证', '已配对设备', '浏览器会话', '机密库', 'MCP 令牌', '分享链接', 'Agent 规则模板',
  ])
  tabs[0]!.dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowDown' }))
  expect(document.activeElement).toBe(tabs[1])
  expect(tabs[0]!.getAttribute('aria-selected')).toBe('true')
  collapsed.value = true
  await nextTick()
  expect(root.querySelector('[role=tab]')).toBe(tabs[0])
  expect(rail.querySelector('[role=tab]')).toBeNull()
  collapsed.value = false
  layoutState.level = 'compact'
  await nextTick()
  expect(root.querySelector('[role=tablist]')?.getAttribute('aria-orientation')).toBe('horizontal')
  tabs[0]!.dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowLeft' }))
  expect(document.activeElement).toBe(tabs[7])
  layoutState.level = 'wide'
  await nextTick()
  expect(rail.querySelector('[role=tab]')).toBe(tabs[0])
  expect(name.value).toBe('平板')
  expect(root.querySelector('#pairing-name')).toBe(name)
  expect(request).toHaveBeenCalledTimes(2)
})

it('only requests desktop settings when connected, without fetching browser credentials', async () => {
  vi.stubGlobal('__CAIRN_DESKTOP__', true)
  updateDesktopConnectivity('network_offline')
  const root = mount()
  const tabs = root.querySelectorAll<HTMLButtonElement>('[role=tab]')
  expect(Array.from(tabs, tab => tab.textContent)).toEqual(['分享链接', 'Agent 规则模板'])
  expect(root.textContent).toContain('当前离线')
  expect(root.querySelector('#pairing-target, [role=switch], .mcp-token-form')).toBeNull()
  tabs[1]!.click()
  await nextTick()
  expect(request).not.toHaveBeenCalled()
  updateDesktopConnectivity('online')
  await vi.waitFor(() => expect(root.textContent).toContain('还没有规则模板'))
  tabs[0]!.click()
  await vi.waitFor(() => expect(root.textContent).toContain('暂无分享链接'))
  const paths = request.mock.calls.map(([path]) => path)
  expect(paths).toContain('/v1/shares')
  expect(paths.some(path => path.startsWith('/v1/agent-rule-templates?'))).toBe(true)
  expect(paths.some(path => path.startsWith('/v1/auth/'))).toBe(false)
})

it('keeps a failed list distinct from an empty one and lets the owner retry', async () => {
  const root = mount()
  await vi.waitFor(() => expect(root.querySelector('#pairing-name')).not.toBeNull())
  request.mockRejectedValueOnce(new Error('暂时无法连接'))
  root.querySelector<HTMLButtonElement>('#settings-tab-devices')!.click()
  await vi.waitFor(() => expect(root.querySelector('[role=alert]')?.textContent).toBe('暂时无法连接'))
  expect(root.textContent).not.toContain('暂无配对设备')
  root.querySelector<HTMLButtonElement>('.settings-message button')!.click()
  await vi.waitFor(() => expect(root.textContent).toContain('暂无配对设备'))
  expect(root.querySelector('[role=alert]')).toBeNull()
})

it('cancels a pending list request and ignores its failure after switching tabs', async () => {
  const root = mount()
  await vi.waitFor(() => expect(root.querySelector('#pairing-name')).not.toBeNull())
  let fail!: (reason: Error) => void
  request.mockReturnValueOnce(new Promise((_, reject) => { fail = reject }))
  root.querySelector<HTMLButtonElement>('#settings-tab-devices')!.click()
  await nextTick()
  const options = request.mock.calls.at(-1)?.[1]
  expect(options?.signal?.aborted).toBe(false)
  root.querySelector<HTMLButtonElement>('#settings-tab-web-sessions')!.click()
  await vi.waitFor(() => expect(root.textContent).toContain('暂无浏览器会话'))
  expect(options?.signal?.aborted).toBe(true)
  fail(new Error('过期请求'))
  await nextTick()
  expect(root.textContent).not.toContain('过期请求')
})

it('confirms enabling LAN and distinguishes persisted preference from effective access', async () => {
  const root = mount()
  await vi.waitFor(() => expect(root.querySelector('[role=switch]')).not.toBeNull())
  const toggle = root.querySelector<HTMLButtonElement>('[role=switch]')!
  expect(root.textContent).toContain('仅监听本机回环地址')
  expect(root.textContent).toContain('局域网明文 HTTP：已关闭')
  confirm.mockResolvedValueOnce(false).mockResolvedValueOnce(true)
  toggle.click()
  await nextTick()
  await vi.waitFor(() => expect(toggle.disabled).toBe(false))
  expect(toggle.getAttribute('aria-checked')).toBe('false')
  expect(request.mock.calls.some(([, options]) => options?.method === 'PUT')).toBe(false)
  toggle.click()
  await vi.waitFor(() => expect(root.textContent).toContain('设置已保存，重启服务后生效'))
  expect(request).toHaveBeenCalledWith('/v1/auth/lan-settings', expect.objectContaining({
    method: 'PUT', body: '{"enabled":true}',
  }))
  expect(toggle.getAttribute('aria-checked')).toBe('true')
  expect(root.textContent).toContain('仅监听本机回环地址')
})

it('shows host-managed LAN listening separately from HTTP and disables the switch', async () => {
  const root = mount(true)
  await vi.waitFor(() => expect(root.querySelector('[role=switch]')).not.toBeNull())
  const toggle = root.querySelector<HTMLButtonElement>('[role=switch]')!
  expect(toggle.disabled).toBe(true)
  expect(root.textContent).toContain('正在监听局域网')
  expect(root.textContent).toContain('局域网明文 HTTP：已关闭')
  expect(root.textContent).toContain('由服务端配置管理')
  toggle.click()
  expect(confirm).not.toHaveBeenCalled()
  expect(request).toHaveBeenCalledTimes(2)
})

it('shows both the current browser and OIDC labels when they apply', async () => {
  const sessions = [
    { id: 'current-oidc', current: true, loginMethod: 'oidc' },
    { id: 'other-oidc', current: false, loginMethod: 'oidc' },
    { id: 'current-loopback', current: true, loginMethod: 'loopback' },
  ].map(session => ({ ...session, userAgent: 'Test browser', refreshExpiresAt: '2026-06-20T00:00:00Z' }))
  const root = mount(false, sessions)
  await vi.waitFor(() => expect(root.querySelector('[role=switch]')).not.toBeNull())
  const tab = [...root.querySelectorAll('button')].find(button => button.textContent === '浏览器会话')!
  tab.click()
  await vi.waitFor(() => expect([...root.querySelectorAll('.settings-pane strong')].map(label => label.textContent))
    .toEqual(['当前浏览器 · OIDC 登录', 'OIDC 登录', '当前浏览器']))
})

it('filters empty userAgent values in browser sessions and shows a copy link button for generated pairing links', async () => {
  const sessions = [{ id: 's1', current: true, loginMethod: 'loopback', userAgent: '   ', refreshExpiresAt: '2026-06-20T00:00:00Z' }]
  const root = mount(false, sessions)
  await vi.waitFor(() => expect(root.querySelector('[role=switch]')).not.toBeNull())
  request.mockResolvedValueOnce({ code: 'abc', link: 'https://cairn.example.test/pair-web#k=xyz', expiresAt: '2026-06-20T00:00:00Z' })
  root.querySelector<HTMLButtonElement>('.pairing-form button[type=submit]')!.click()
  await vi.waitFor(() => expect(root.textContent).toContain('复制配对链接'))
  root.querySelector<HTMLButtonElement>('#settings-tab-web-sessions')!.click()
  await vi.waitFor(() => {
    const meta = root.querySelector('.settings-copy p')?.textContent ?? ''
    expect(meta.startsWith(' · ')).toBe(false)
    expect(meta.length).toBeGreaterThan(0)
  })
})

it('initializes auth tab synchronously from query without wasted connection requests and loads web sessions', async () => {
  const prevUrl = window.location.href
  window.history.replaceState(null, '', '/settings?tab=auth')
  try {
    const sessions = [{ id: 's1', current: true, loginMethod: 'loopback', userAgent: 'UA', refreshExpiresAt: '2026-06-20T00:00:00Z' }]
    request.mockImplementation(async path => {
      if (path === '/v1/auth/web-sessions') return sessions
      if (path === '/v1/auth/external-settings') return {
        hostManagedPolicy: false, allowLocalLoopbackWithoutLogin: false, loopbackRequirePairing: false,
        canonicalOrigin: 'https://cairn.example.test', publicOriginIsHttps: true,
        outboundProxyConfigured: false, proxyAllowCustomOidc: false, allowPrivateOidcHosts: false,
        disableDbExternalAuth: false, externalAuthConfigured: false, providers: [], bindings: [],
      }
      return {}
    })
    const root = document.createElement('div')
    document.body.append(root)
    const mounted = createApp({ render: () => h(PersonalSettings) })
    mounted.mount(root)
    apps.push(mounted)
    await vi.waitFor(() => expect(root.textContent).toContain('全局策略'))
    expect(request.mock.calls.some(([path]) => path === '/v1/auth/lan-settings')).toBe(false)
    expect(request.mock.calls.some(([path]) => path === '/v1/auth/web-sessions')).toBe(true)
  } finally {
    window.history.replaceState(null, '', prevUrl)
  }
})

it('filters and searches shares, then writes back an edited share in place', async () => {
  const root = mount()
  await vi.waitFor(() => expect(root.querySelector('#pairing-name')).not.toBeNull())
  const shares = [
    { id: 'share-active', url: '/share/active-slug', workspaceId: 'w1', fileNodeId: 'n1',
      workspaceName: '研究空间', nodeName: '指南.md', scope: 'page', label: '发布说明',
      codeVersion: 1, updatedAt: null, createdAt: '2026-01-01T00:00:00Z', expiresAt: '2099-01-01T00:00:00Z',
      pausedAt: null, disabledAt: null, requiresCode: false, includeSubpages: false },
    { id: 'share-active-2', url: '/share/second-slug', workspaceId: 'w1', fileNodeId: 'n2',
      workspaceName: '个人笔记', nodeName: '', scope: 'workspace', label: '',
      codeVersion: 1, updatedAt: null, createdAt: '2026-01-02T00:00:00Z', expiresAt: null,
      pausedAt: null, disabledAt: null, requiresCode: true, includeSubpages: true },
    { id: 'share-paused', url: '/share/paused-slug', workspaceId: 'w1', fileNodeId: 'n3',
      workspaceName: '研究空间', nodeName: '草稿.md', scope: 'subtree', label: '暂停中',
      codeVersion: 1, updatedAt: null, createdAt: '2026-01-03T00:00:00Z', expiresAt: null,
      pausedAt: '2026-02-01T00:00:00Z', disabledAt: null, requiresCode: false, includeSubpages: true },
    { id: 'share-expired', url: '/share/expired-slug', workspaceId: 'w1', fileNodeId: 'n4',
      workspaceName: '研究空间', nodeName: '旧页.md', scope: 'page', label: '',
      codeVersion: 1, updatedAt: null, createdAt: '2026-01-04T00:00:00Z', expiresAt: '2020-01-01T00:00:00Z',
      pausedAt: null, disabledAt: null, requiresCode: false, includeSubpages: false },
    { id: 'share-disabled', url: '/share/disabled-slug', workspaceId: 'w1', fileNodeId: 'n5',
      workspaceName: '归档', nodeName: '归档.md', scope: 'page', label: '已下线',
      codeVersion: 1, updatedAt: null, createdAt: '2026-01-05T00:00:00Z', expiresAt: null,
      pausedAt: null, disabledAt: '2026-02-01T00:00:00Z', requiresCode: false, includeSubpages: false },
  ]
  request.mockImplementation(async (path, options) => {
    if (path === '/v1/shares') return shares
    if (path === '/v1/shares/share-active' && options?.method === 'PATCH') {
      return { ...shares[0], label: '新标签', codeVersion: 2 }
    }
    return {}
  })
  root.querySelector<HTMLButtonElement>('#settings-tab-shares')!.click()
  await vi.waitFor(() => expect(root.textContent).toContain('研究空间'))
  await vi.waitFor(() => expect(root.querySelectorAll('.settings-row')).toHaveLength(5))
  expect(root.textContent).toContain('全部 (5)')
  expect(root.textContent).toContain('生效中 (2)')
  expect(root.textContent).toContain('已暂停 (1)')
  expect(root.textContent).toContain('已过期 (1)')
  expect(root.textContent).toContain('已禁用 (1)')
  expect(root.textContent).toContain('发布说明')
  expect(root.textContent).toContain('指南.md')

  const filterButton = (label: string) => [...root.querySelectorAll<HTMLButtonElement>('.share-filter')]
    .find(button => button.textContent?.includes(label))!
  filterButton('已暂停').click()
  await nextTick()
  expect(root.querySelectorAll('.settings-row')).toHaveLength(1)
  expect(root.textContent).toContain('暂停中')
  filterButton('全部').click()
  await nextTick()
  expect(root.querySelectorAll('.settings-row')).toHaveLength(5)

  const search = root.querySelector<HTMLInputElement>('.share-search')!
  search.value = '指南'
  search.dispatchEvent(new Event('input'))
  await nextTick()
  expect(root.querySelectorAll('.settings-row')).toHaveLength(1)
  search.value = '发布说明'
  search.dispatchEvent(new Event('input'))
  await nextTick()
  expect(root.querySelectorAll('.settings-row')).toHaveLength(1)
  search.value = 'second-slug'
  search.dispatchEvent(new Event('input'))
  await nextTick()
  expect(root.querySelectorAll('.settings-row')).toHaveLength(1)
  search.value = ''
  search.dispatchEvent(new Event('input'))
  await nextTick()

  const activeRow = [...root.querySelectorAll<HTMLElement>('.settings-row')]
    .find(row => row.textContent?.includes('发布说明'))!
  const editButton = [...activeRow.querySelectorAll<HTMLButtonElement>('button')]
    .find(button => button.textContent?.trim() === '编辑')!
  editButton.click()
  await vi.waitFor(() => expect(document.body.querySelector('[data-testid="share-edit-label"]')).not.toBeNull())
  const labelInput = document.body.querySelector<HTMLInputElement>('[data-testid="share-edit-label"]')!
  expect(labelInput.value).toBe('发布说明')
  labelInput.value = '新标签'
  labelInput.dispatchEvent(new Event('input'))
  const saveButton = [...document.body.querySelectorAll<HTMLButtonElement>('.el-dialog button')]
    .find(button => button.textContent?.trim() === '保存')!
  saveButton.click()
  await vi.waitFor(() => expect(request).toHaveBeenCalledWith('/v1/shares/share-active', expect.objectContaining({
    method: 'PATCH',
    body: JSON.stringify({
      label: '新标签', expiryMode: 'keep', durationHours: null, accessCodeMode: 'keep', accessCode: null,
    }),
  })))
  await vi.waitFor(() => expect(root.textContent).toContain('新标签'))
  await vi.waitFor(() => expect(document.body.querySelector('[data-testid="share-edit-label"]')).toBeNull())
})

it('reveals the deep-linked vault tab on mount, horizontal resize and selection without moving focus or ancestors', async () => {
  const previous = location.href
  const outside = document.createElement('button')
  document.body.append(outside)
  outside.focus()
  layoutState.level = 'compact'
  window.history.replaceState(null, '', '/settings?tab=vault')
  vi.stubGlobal('fetch', vi.fn(async () => Response.json({ state: 'uninitialized', unlocked: false })))
  let resize: (() => void) | undefined
  vi.stubGlobal('ResizeObserver', class {
    constructor(private callback: () => void) {}
    observe(el: HTMLElement) { if (el.matches('[role=tablist]')) resize = this.callback }
    disconnect() {}
  })
  let width = 390
  const rect = vi.spyOn(HTMLElement.prototype, 'getBoundingClientRect').mockImplementation(function (this: HTMLElement) {
    if (this.matches('[role=tablist]')) return new DOMRect(10, 30, width, 56)
    const x = this.id === 'settings-tab-vault' ? 520 : 12
    return new DOMRect(10 + x - (this.parentElement?.scrollLeft ?? 0), 36, 95.5, 44)
  })
  const scroll = vi.spyOn(HTMLElement.prototype, 'scrollIntoView')
  try {
    const root = mount()
    await nextTick()
    const list = root.querySelector<HTMLElement>('[role=tablist]')!
    const vault = root.querySelector<HTMLElement>('#settings-tab-vault')!
    expect(vault.getAttribute('aria-selected')).toBe('true')
    expect(vault.getBoundingClientRect().right).toBeLessThanOrEqual(list.getBoundingClientRect().right)
    width = 320
    resize!()
    expect(vault.getBoundingClientRect().right).toBeLessThanOrEqual(list.getBoundingClientRect().right)
    const offset = list.scrollLeft
    width = 390
    resize!()
    expect(list.scrollLeft).toBe(offset)
    const first = root.querySelector<HTMLButtonElement>('#settings-tab-connection')!
    first.click()
    await nextTick()
    expect(first.getBoundingClientRect().left).toBeGreaterThanOrEqual(list.getBoundingClientRect().left)
    expect(scroll).not.toHaveBeenCalled()
    expect(document.activeElement).toBe(outside)
  } finally {
    scroll.mockRestore()
    rect.mockRestore()
    window.history.replaceState(null, '', previous)
  }
})
