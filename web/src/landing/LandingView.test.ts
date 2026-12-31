// @vitest-environment happy-dom
import { createApp, nextTick, type App } from 'vue'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import LandingView from './LandingView.vue'

type Props = {
  signedIn?: boolean
  oidcEnabled?: boolean
  oidcLoginUrl?: string | null
  providers?: { slug: string; kind: string; displayName: string; loginUrl: string }[]
  canBootstrap?: boolean
  canonicalOrigin?: string
  demoStudioEnabled?: boolean
}

let app: App | undefined
let prevLang = ''
let prevTitle = ''

beforeEach(() => {
  prevLang = document.documentElement.lang
  prevTitle = document.title
  localStorage.clear()
})

afterEach(() => {
  app?.unmount()
  app = undefined
  document.body.replaceChildren()
  localStorage.clear()
  vi.restoreAllMocks()
  document.documentElement.lang = prevLang
  document.title = prevTitle
})

function mountLanding(props: Props = {}) {
  const host = document.createElement('div')
  document.body.append(host)
  const onEnterWorkbench = vi.fn()
  const onOpenLogin = vi.fn()
  const onOpenDemoStudio = vi.fn()
  const onBootstrap = vi.fn()
  app = createApp(LandingView, {
    signedIn: false,
    oidcEnabled: false,
    oidcLoginUrl: null,
    canBootstrap: false,
    canonicalOrigin: 'https://notes.example.test',
    ...props,
    onEnterWorkbench,
    onOpenLogin,
    onOpenDemoStudio,
    onBootstrap,
  })
  app.mount(host)
  return { host, onEnterWorkbench, onOpenLogin, onOpenDemoStudio, onBootstrap }
}

it('renders Chinese by default, toggles to English, persists language, and restores document metadata on unmount', async () => {
  document.documentElement.lang = 'fr'
  document.title = 'Previous Title'
  const { host } = mountLanding()
  expect(document.documentElement.lang).toBe('zh-CN')
  expect(host.querySelector('h1')?.textContent).toContain('一座只属于你的个人知识')
  expect(host.querySelector('.agent-setup-link')?.getAttribute('href')).toBe('https://notes.example.test/agent-setup.md')
  expect(host.textContent).toContain('https://notes.example.test/mcp')
  expect(host.innerHTML).not.toContain('Deron' + 'Qi')

  host.querySelector<HTMLButtonElement>('.site-header .lang-btn[data-lang="en"]')!.click()
  await nextTick()
  expect(document.documentElement.lang).toBe('en')
  expect(host.querySelector('h1')?.textContent).toContain('A personal workspace')
  expect(localStorage.getItem('cairn.landing.lang.v1')).toBe('en')

  app!.unmount()
  app = undefined
  expect(document.documentElement.lang).toBe('fr')
  expect(document.title).toBe('Previous Title')
})

it('remains usable when localStorage throws', async () => {
  vi.spyOn(Storage.prototype, 'getItem').mockImplementation(() => { throw new Error('blocked') })
  vi.spyOn(Storage.prototype, 'setItem').mockImplementation(() => { throw new Error('blocked') })
  const { host } = mountLanding()
  expect(host.querySelector('h1')?.textContent).toContain('一座只属于你的个人知识')
  host.querySelector<HTMLButtonElement>('.site-header .lang-btn[data-lang="en"]')!.click()
  await nextTick()
  expect(host.querySelector('h1')?.textContent).toContain('A personal workspace')
})

it('switches Hero A/B mode and supports click and keyboard navigation on workbench and agent tablists', async () => {
  const { host } = mountLanding()
  const summaryBtn = host.querySelector<HTMLButtonElement>('[data-hero-mode="summary"]')!
  const heroImg = host.querySelector<HTMLImageElement>('img.hero-screen')!
  const initialAlt = heroImg.alt
  summaryBtn.click()
  await nextTick()
  expect(summaryBtn.getAttribute('aria-pressed')).toBe('true')
  expect(heroImg.alt).not.toBe(initialAlt)

  const treeTab = host.querySelector<HTMLButtonElement>('#landing-tab-tree')!
  treeTab.focus()
  treeTab.dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowRight', bubbles: true }))
  await nextTick()
  expect(host.querySelector('#landing-tab-summary')?.getAttribute('aria-selected')).toBe('true')
  expect(host.querySelector<HTMLElement>('#landing-panel-summary')?.hidden).toBe(false)
  expect(host.querySelector<HTMLElement>('#landing-panel-tree')?.hidden).toBe(true)

  const summaryTab = host.querySelector<HTMLButtonElement>('#landing-tab-summary')!
  summaryTab.dispatchEvent(new KeyboardEvent('keydown', { key: 'End', bubbles: true }))
  await nextTick()
  expect(host.querySelector('#landing-tab-offline')?.getAttribute('aria-selected')).toBe('true')

  const offlineTab = host.querySelector<HTMLButtonElement>('#landing-tab-offline')!
  offlineTab.dispatchEvent(new KeyboardEvent('keydown', { key: 'Home', bubbles: true }))
  await nextTick()
  expect(host.querySelector('#landing-tab-tree')?.getAttribute('aria-selected')).toBe('true')

  const mcpTab = host.querySelector<HTMLButtonElement>('#landing-agent-tab-mcp')!
  mcpTab.click()
  await nextTick()
  expect(host.querySelector<HTMLElement>('#landing-agent-panel-mcp')?.hidden).toBe(false)
  expect(host.querySelector('#landing-agent-panel-mcp code')?.textContent).toContain('https://notes.example.test/mcp')
})

it('renders PersonalLocal unpaired CTAs and optional local workbench bootstrap', async () => {
  const unpaired = mountLanding({ oidcEnabled: false, canBootstrap: false })
  expect(unpaired.host.querySelector('a.oidc-login')).toBeNull()
  expect(unpaired.host.textContent).not.toContain('使用本机恢复登录')
  const pairBtn = [...unpaired.host.querySelectorAll<HTMLButtonElement>('.hero-ctas button')]
    .find(btn => btn.textContent?.trim() === '配对此浏览器')!
  pairBtn.click()
  expect(unpaired.onOpenLogin).toHaveBeenCalledOnce()

  app!.unmount()
  unpaired.host.remove()

  const local = mountLanding({ oidcEnabled: false, canBootstrap: true })
  const localBtn = [...local.host.querySelectorAll<HTMLButtonElement>('.hero-ctas button')]
    .find(btn => btn.textContent?.trim() === '进入本机工作台')!
  localBtn.click()
  expect(local.onBootstrap).toHaveBeenCalledOnce()
})

it('renders exactly one OIDC link and one local recovery button when enabled', () => {
  const { host, onBootstrap, onOpenLogin } = mountLanding({
    oidcEnabled: true,
    oidcLoginUrl: '/v1/auth/oidc/login',
    canBootstrap: true,
  })
  const oidcLinks = [...host.querySelectorAll<HTMLAnchorElement>('a')]
    .filter(anchor => anchor.textContent?.trim() === '使用 OIDC 登录')
  expect(oidcLinks).toHaveLength(1)
  expect(oidcLinks[0]!.getAttribute('href')).toBe('/v1/auth/oidc/login')

  const recoveryButtons = [...host.querySelectorAll<HTMLButtonElement>('button')]
    .filter(btn => btn.textContent?.trim() === '使用本机恢复登录')
  expect(recoveryButtons).toHaveLength(1)
  recoveryButtons[0]!.click()
  expect(onBootstrap).toHaveBeenCalledOnce()

  const pairBtn = [...host.querySelectorAll<HTMLButtonElement>('.hero-ctas button')]
    .find(btn => btn.textContent?.trim() === '配对此浏览器')!
  pairBtn.click()
  expect(onOpenLogin).toHaveBeenCalledOnce()
})

it('renders signed-in CTA that emits enter-workbench', () => {
  const { host, onEnterWorkbench } = mountLanding({ signedIn: true })
  expect(host.querySelector('a.oidc-login')).toBeNull()
  const enterBtn = host.querySelector<HTMLButtonElement>('.hero-ctas button.btn-primary')!
  expect(enterBtn.textContent?.trim()).toBe('进入工作台')
  enterBtn.click()
  expect(onEnterWorkbench).toHaveBeenCalledOnce()
})

it('implements Scheme A hero CTA for 0, 1 valid, 1 invalid, and multiple providers', async () => {
  // 1 valid provider -> direct login button
  const one = mountLanding({
    providers: [{ slug: 'google', kind: 'google', displayName: 'Google', loginUrl: '/v1/auth/oidc/providers/google/login' }],
  })
  const direct = one.host.querySelector<HTMLAnchorElement>('.hero-ctas a.oidc-login')!
  expect(direct.textContent?.trim()).toBe('使用 Google 登录')
  expect(direct.getAttribute('href')).toBe('/v1/auth/oidc/providers/google/login')
  app!.unmount(); app = undefined; one.host.remove()

  // 1 invalid provider URL -> falls back to /login button
  const invalid = mountLanding({
    providers: [{ slug: 'google', kind: 'google', displayName: 'Google', loginUrl: 'https://evil.example.test/steal' }],
  })
  expect(invalid.host.querySelector('.hero-ctas a.oidc-login')).toBeNull()
  const fallbackBtn = invalid.host.querySelector<HTMLButtonElement>('.hero-ctas button.btn-primary')!
  expect(fallbackBtn.textContent?.trim()).toBe('登录工作台')
  fallbackBtn.click()
  expect(invalid.onOpenLogin).toHaveBeenCalledOnce()
  app!.unmount(); app = undefined; invalid.host.remove()

  // >= 2 valid providers -> single 登录工作台 button navigating to /login
  const multi = mountLanding({
    providers: [
      { slug: 'google', kind: 'google', displayName: 'Google', loginUrl: '/v1/auth/oidc/providers/google/login' },
      { slug: 'github', kind: 'github', displayName: 'GitHub', loginUrl: '/v1/auth/oidc/providers/github/login' },
    ],
  })
  expect(multi.host.querySelector('.hero-ctas a.oidc-login')).toBeNull()
  const signInBtn = multi.host.querySelector<HTMLButtonElement>('.hero-ctas button.btn-primary')!
  expect(signInBtn.textContent?.trim()).toBe('登录工作台')
  signInBtn.click()
  expect(multi.onOpenLogin).toHaveBeenCalledOnce()
})

it('shows Demo Studio CTA only when demoStudioEnabled is true and localizes it', async () => {
  const hidden = mountLanding()
  expect(hidden.host.querySelector('.demo-studio-cta')).toBeNull()
  app!.unmount(); app = undefined; hidden.host.remove()

  const enabled = mountLanding({ demoStudioEnabled: true })
  const cta = enabled.host.querySelector<HTMLAnchorElement>('.demo-studio-cta')!
  expect(cta).not.toBeNull()
  expect(cta.getAttribute('href')).toBe('/demo/studio')
  expect(cta.textContent?.trim()).toBe('交互式工作台示例')
  cta.click()
  expect(enabled.onOpenDemoStudio).toHaveBeenCalledOnce()

  enabled.host.querySelector<HTMLButtonElement>('.site-header .lang-btn[data-lang="en"]')!.click()
  await nextTick()
  expect(cta.textContent?.trim()).toBe('Interactive Studio Demo')
})

it('copies the localized agent quick-start prompt', async () => {
  const writeText = vi.fn().mockResolvedValue(undefined)
  Object.defineProperty(window, 'isSecureContext', { value: true, configurable: true })
  Object.defineProperty(navigator, 'clipboard', { value: { writeText }, configurable: true })
  const { host } = mountLanding()
  const button = host.querySelector<HTMLButtonElement>('[data-copy-target="deploy-agent"]')!
  const box = button.closest('.quickstart-box')!
  expect(box.querySelector('pre')?.textContent).toContain('第一阶段：介绍 Cairn')

  button.click()
  await vi.waitFor(() => expect(box.querySelector('.copy-status')?.textContent).toBe('已复制到剪贴板。'))
  const zhPrompt = writeText.mock.calls[0]![0] as string
  expect(zhPrompt).toContain('https://github.com/LazyWorkshopCreate/Cairn')
  expect(zhPrompt).toContain('在我明确授权前，不要执行任何会修改我电脑或服务器的命令')

  host.querySelector<HTMLButtonElement>('.site-header .lang-btn[data-lang="en"]')!.click()
  await nextTick()
  expect(box.querySelector('.copy-status')?.textContent).toBe('')
  button.click()
  await vi.waitFor(() => expect(writeText).toHaveBeenCalledTimes(2))
  const enPrompt = writeText.mock.calls[1]![0] as string
  expect(enPrompt).toContain('Phase 3: Deploy after I authorize it')
  expect(enPrompt).toContain('cairn-server pair web')
})