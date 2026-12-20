import { createApp, h, nextTick, type App } from 'vue'
import { afterEach, expect, it, vi } from 'vitest'
import { api } from './api'
import { confirmAction } from './dialog'
import PersonalSettings from './PersonalSettings.vue'

vi.mock('./api', async original => ({ ...await original<typeof import('./api')>(), api: vi.fn() }))
vi.mock('./dialog', () => ({ confirmAction: vi.fn() }))
const request = vi.mocked(api)
const confirm = vi.mocked(confirmAction)
const apps: App[] = []

afterEach(() => {
  apps.splice(0).forEach(app => app.unmount())
  document.body.replaceChildren()
  vi.resetAllMocks()
})

function mount(hostManaged = false, sessions: unknown[] = []) {
  const initial = { enabled: false, effectiveLanListening: hostManaged, effectiveLanHttpEnabled: false,
    restartRequired: false, hostManaged }
  request.mockImplementation(async (path, options) => {
    if (path.endsWith('/config')) return { canonicalOrigin: 'http://127.0.0.1:18760' }
    if (path.endsWith('/web-sessions')) return sessions
    return options?.method === 'PUT' ? { ...initial, enabled: true, restartRequired: true } : initial
  })
  const root = document.createElement('div')
  document.body.append(root)
  const app = createApp({ render: () => h(PersonalSettings) })
  app.mount(root)
  apps.push(app)
  return root
}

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
