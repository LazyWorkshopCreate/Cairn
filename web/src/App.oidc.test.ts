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
    routes: [
      { path: '/', name: 'home', component: { render: () => null } },
      { path: '/welcome', name: 'welcome', component: { render: () => null } },
      { path: '/login', name: 'login', component: { render: () => null } },
      { path: '/knowledge', name: 'knowledge', component: { render: () => null } },
    ],
  })
  await router.push(path)
  app = createApp(CairnApp).use(router)
  app.mount(root)
  return { root, router, config }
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
  expect(root.querySelector('h1')?.textContent).toBe('配对此浏览器')
  expect(root.querySelector('nav, .workbench, #module-navigation')).toBeNull()
  expect(root.textContent).not.toContain('LocalOwner')
  const input = root.querySelector<HTMLInputElement>('#pairing-link')!
  input.value = '/knowledge'
  input.dispatchEvent(new Event('input'))
  root.querySelector('form')!.dispatchEvent(new Event('submit', { cancelable: true }))
  await vi.waitFor(() => expect(root.querySelector('[role=alert]')?.id).toBe(input.getAttribute('aria-describedby')))
  expect(request.mock.calls.map(([path]) => path)).toEqual(['/v1/auth/config'])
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

it('separates transient /v1/auth/config failures from #pairing-link errors and offers retry', async () => {
  request.mockRejectedValueOnce(new Error('服务暂不可用'))
  const root = document.createElement('div')
  document.body.appendChild(root)
  const { createApp } = await import('vue')
  const { createRouter, createMemoryHistory } = await import('vue-router')
  const { default: AppComponent } = await import('./App.vue')
  const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/:pathMatch(.*)*', component: { template: '<div />' } }] })
  await router.push('/')
  const app = createApp(AppComponent)
  app.use(router).mount(root)
  await vi.waitFor(() => expect(root.querySelector('.pairing-config-error')?.textContent).toContain('服务暂不可用'))
  expect(root.querySelector('#pairing-error')).toBeNull()
  expect(root.querySelector('#pairing-link')?.getAttribute('aria-describedby')).toBeNull()
  const retryBtn = [...root.querySelectorAll('button')].find(b => b.textContent?.trim() === '重试')!
  expect(retryBtn).toBeDefined()
  retryBtn.click()
  await vi.waitFor(() => expect(request).toHaveBeenCalledTimes(2))
  app.unmount()
  root.remove()
})

it('renders LandingView on unauthenticated / with zero workspace fetch and opens /login on pair click', async () => {
  const { root, router } = await mount({ oidcEnabled: false, oidcLoginUrl: null }, '/')
  await vi.waitFor(() => expect(root.querySelector('.cairn-landing h1')?.textContent).toContain('一座只属于你的个人知识'))
  expect(request.mock.calls.map(([path]) => path)).toEqual(['/v1/auth/config'])
  const pairBtn = [...root.querySelectorAll<HTMLButtonElement>('.hero-ctas button')]
    .find(btn => btn.textContent?.trim() === '配对此浏览器')!
  pairBtn.click()
  await vi.waitFor(() => expect(router.currentRoute.value.name).toBe('login'))
  await vi.waitFor(() => expect(root.querySelector('h1')?.textContent).toBe('配对此浏览器'))
  expect(root.querySelector('.pairing-welcome-link a')?.getAttribute('href')).toBe('/welcome')
})

it('renders LandingView on / in PersonalOidc mode and falls back to pairing-guide on oidc_error', async () => {
  const landing = await mount({ loopbackBootstrap: true }, '/')
  await vi.waitFor(() => expect(landing.root.querySelector('.cairn-landing')).not.toBeNull())
  const oidcLinks = [...landing.root.querySelectorAll<HTMLAnchorElement>('a.oidc-login')]
  expect(oidcLinks).toHaveLength(1)
  expect(oidcLinks[0]!.textContent?.trim()).toBe('使用 OIDC 登录')
  expect(new URL(oidcLinks[0]!.href).searchParams.get('returnTo')).toBeNull()
  expect([...landing.root.querySelectorAll('button')].filter(btn => btn.textContent?.trim() === '使用本机恢复登录')).toHaveLength(1)
  expect(request).not.toHaveBeenCalledWith('/v1/auth/bootstrap')
  app!.unmount()
  app = undefined
  landing.root.remove()

  const failed = await mount({ loopbackBootstrap: true }, '/?oidc_error=access_denied')
  await vi.waitFor(() => expect(failed.root.querySelector('.pairing-guide')).not.toBeNull())
  expect(failed.root.querySelector('.cairn-landing')).toBeNull()
  expect(failed.root.querySelector('[role=alert]')?.textContent).toContain('OIDC 登录被拒绝')
})

it('auto-bootstraps direct loopback PersonalLocal on / and redirects to /knowledge', async () => {
  const { root, router } = await mount({ oidcEnabled: false, oidcLoginUrl: null, loopbackBootstrap: true }, '/')
  await vi.waitFor(() => expect(root.textContent).toContain('退出登录'))
  expect(router.currentRoute.value.path).toBe('/knowledge')
  expect(request).toHaveBeenCalledWith('/v1/auth/bootstrap')
})

it('keeps /welcome visible when authenticated and enters /knowledge on CTA click', async () => {
  const { root, router } = await mount({ paired: true, loopbackBootstrap: true }, '/knowledge')
  await vi.waitFor(() => expect(root.textContent).toContain('退出登录'))
  await router.push('/welcome')
  await vi.waitFor(() => expect(root.querySelector('.cairn-landing')).not.toBeNull())
  expect(router.currentRoute.value.name).toBe('welcome')
  const enterBtn = root.querySelector<HTMLButtonElement>('.cairn-landing .hero-ctas button.btn-primary')!
  expect(enterBtn.textContent?.trim()).toBe('进入工作台')
  enterBtn.click()
  await vi.waitFor(() => expect(router.currentRoute.value.path).toBe('/knowledge'))
  await vi.waitFor(() => expect(root.textContent).toContain('退出登录'))
})

it('renders multi-provider buttons and never auto-bootstraps when autoLoopbackBootstrap is false', async () => {
  const { root } = await mount({
    oidcEnabled: false,
    oidcLoginUrl: null,
    externalAuthEnabled: true,
    autoLoopbackBootstrap: false,
    loopbackBootstrap: false,
    providers: [
      { slug: 'google', kind: 'google', displayName: 'Google', loginUrl: '/v1/auth/oidc/providers/google/login' },
      { slug: 'github', kind: 'github', displayName: 'GitHub', loginUrl: '/v1/auth/oidc/providers/github/login' },
    ],
  }, '/login')
  await vi.waitFor(() => expect(root.querySelectorAll('a.oidc-login')).toHaveLength(2))
  const labels = [...root.querySelectorAll('a.oidc-login')].map(a => a.textContent)
  expect(labels).toEqual(['使用 Google 登录', '使用 GitHub 登录'])
  expect(request).not.toHaveBeenCalledWith('/v1/auth/bootstrap')
})

it('bypasses LandingView on /welcome when oidc_error is present and shows localized error', async () => {
  const { root } = await mount({
    oidcEnabled: false,
    externalAuthEnabled: true,
    autoLoopbackBootstrap: false,
    providers: [],
  }, '/welcome?oidc_error=bind_session_mismatch')
  await vi.waitFor(() => expect(root.querySelector('.pairing-guide')).not.toBeNull())
  expect(root.querySelector('.cairn-landing')).toBeNull()
  expect(root.querySelector('[role=alert]')?.textContent).toContain('绑定请求与当前浏览器会话不匹配')
})
