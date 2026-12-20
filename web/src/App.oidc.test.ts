import { createApp, defineComponent, h, type App } from 'vue'
import { createMemoryHistory, createRouter } from 'vue-router'
import { afterEach, expect, it, vi } from 'vitest'
import { api, type BrowserAuthConfig } from './api'
import CairnApp from './App.vue'

vi.mock('./api', async original => ({ ...await original<typeof import('./api')>(), api: vi.fn() }))
vi.mock('./WorkbenchView.vue', () => ({
  default: defineComponent({
    emits: ['logout'],
    setup(_, { emit }) { return () => h('button', { onClick: () => emit('logout') }, '退出登录') },
  }),
}))

const request = vi.mocked(api)
const signedOutKey = 'cairn.browser.signedOut'
let app: App | undefined

afterEach(() => {
  app?.unmount()
  app = undefined
  document.body.replaceChildren()
  sessionStorage.clear()
  request.mockReset()
})

async function mount(overrides: Partial<BrowserAuthConfig>, path = '/knowledge') {
  const config: BrowserAuthConfig = {
    paired: false, loopbackBootstrap: false, refreshAvailable: false,
    oidcEnabled: true, oidcLoginUrl: '/v1/auth/oidc/login', canonicalOrigin: location.origin, ...overrides,
  }
  request.mockImplementation(async endpoint => {
    if (endpoint === '/v1/auth/config') return config
    if (endpoint === '/v1/auth/bootstrap') return {}
    if (endpoint === '/v1/workspaces') return {
      defaultWorkspaceId: 'default', workspaces: [{ id: 'default', ownerUserId: 'owner' }],
    }
    throw new Error('Unexpected request')
  })
  const root = document.createElement('div')
  document.body.append(root)
  const router = createRouter({
    history: createMemoryHistory(),
    routes: [{ path: '/knowledge', component: { render: () => null } }],
  })
  await router.push(path)
  app = createApp(CairnApp).use(router)
  app.mount(root)
  return { root, config }
}

it('shows OIDC login and a localized callback error while keeping browser pairing available', async () => {
  const { root } = await mount({}, '/knowledge?oidc_error=access_denied&view=detail')
  await vi.waitFor(() => expect(root.querySelector('[role=alert]')?.textContent).toContain('OIDC 登录被拒绝'))
  const login = root.querySelector<HTMLAnchorElement>('a.oidc-login')!
  expect(login.textContent).toBe('使用 OIDC 登录')
  expect(new URL(login.href).searchParams.get('returnTo')).toBe('/knowledge?view=detail')
  expect(root.textContent).toContain('继续配对')
  expect(root.textContent).not.toContain('使用本机恢复登录')
})

it('hides the OIDC option in PersonalLocal mode', async () => {
  const { root } = await mount({ oidcEnabled: false, oidcLoginUrl: null })
  await vi.waitFor(() => expect(root.textContent).toContain('继续配对'))
  expect(root.querySelector('a.oidc-login')).toBeNull()
})

it('requires an explicit recovery click after logout, including on reload', async () => {
  const { root } = await mount({ paired: true, loopbackBootstrap: true })
  await vi.waitFor(() => expect(root.textContent).toContain('退出登录'))
  root.querySelector('button')!.click()
  await vi.waitFor(() => expect(root.textContent).toContain('使用本机恢复登录'))
  expect(sessionStorage.getItem(signedOutKey)).toBe('true')
  app!.unmount()
  const reloaded = await mount({ loopbackBootstrap: true })
  await vi.waitFor(() => expect(reloaded.root.textContent).toContain('使用本机恢复登录'))
  expect(request).not.toHaveBeenCalledWith('/v1/auth/bootstrap')
  reloaded.root.querySelector<HTMLButtonElement>('.secondary-button')!.click()
  await vi.waitFor(() => expect(reloaded.root.textContent).toContain('退出登录'))
  expect(request).toHaveBeenCalledWith('/v1/auth/bootstrap')
  expect(sessionStorage.getItem(signedOutKey)).toBeNull()
})

it('keeps the optional OIDC loopback recovery manual on a fresh load', async () => {
  const { root } = await mount({ loopbackBootstrap: true }, '/knowledge?oidcError=provider_error')
  await vi.waitFor(() => expect(root.textContent).toContain('使用本机恢复登录'))
  expect(root.querySelector('[role=alert]')?.textContent).toContain('OIDC 登录已取消')
  expect(request).not.toHaveBeenCalledWith('/v1/auth/bootstrap')
})

it.each(['https://cairn.example.test', 'http://localhost:18760'])(
  'uses the canonical login at %s alongside manual loopback recovery', async canonicalOrigin => {
    const oidcLoginUrl = canonicalOrigin + '/v1/auth/oidc/login'
    const { root } = await mount({ canonicalOrigin, oidcLoginUrl, loopbackBootstrap: true },
      '/knowledge?oidcError=provider_error&view=detail&oidc_error=invalid_callback#selection')
    await vi.waitFor(() => expect(root.textContent).toContain('使用本机恢复登录'))
    const login = new URL(root.querySelector<HTMLAnchorElement>('a.oidc-login')!.href)
    expect(login.origin + login.pathname).toBe(oidcLoginUrl)
    expect(login.searchParams.get('returnTo')).toBe('/knowledge?view=detail#selection')
    expect(request).not.toHaveBeenCalledWith('/v1/auth/bootstrap')
    root.querySelector<HTMLButtonElement>('.secondary-button')!.click()
    await vi.waitFor(() => expect(root.textContent).toContain('退出登录'))
    expect(request).toHaveBeenCalledWith('/v1/auth/bootstrap')
  },
)

it.each([
  ['https://cairn.example.test', 'https://other.example.test/v1/auth/oidc/login'],
  ['ftp://cairn.example.test', 'ftp://cairn.example.test/v1/auth/oidc/login'],
  ['https://cairn.example.test/path', 'https://cairn.example.test/path/v1/auth/oidc/login'],
  ['https://cairn.example.test', '/v1/auth/oidc/login?returnTo=/'],
])('rejects an invalid OIDC login for canonical origin %s (%s)', async (canonicalOrigin, oidcLoginUrl) => {
  const { root } = await mount({ canonicalOrigin, oidcLoginUrl })
  await vi.waitFor(() => expect(root.textContent).toContain('继续配对'))
  expect(root.querySelector('a.oidc-login')).toBeNull()
})
