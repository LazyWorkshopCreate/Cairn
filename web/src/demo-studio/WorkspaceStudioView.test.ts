// @vitest-environment happy-dom
import { createApp, defineComponent, h, nextTick, type App } from 'vue'
import { createMemoryHistory, createRouter } from 'vue-router'
import { afterEach, expect, it, vi } from 'vitest'
import { api } from '../api'
import CairnApp from '../App.vue'
import { layoutState } from '../mobile/layout'
import WorkspaceStudioView from './WorkspaceStudioView.vue'

vi.mock('../api', async original => ({ ...await original<typeof import('../api')>(), api: vi.fn() }))
vi.mock('element-plus', async original => {
  const actual = await original<typeof import('element-plus')>()
  return {
    ...actual,
    ElDialog: defineComponent({
      props: { modelValue: Boolean, title: String },
      setup(props, { slots }) {
        return () => props.modelValue
          ? h('div', { class: 'mock-dialog', role: 'dialog', 'aria-label': props.title }, [
            h('div', { class: 'el-dialog__title' }, props.title),
            slots.default?.(),
          ])
          : null
      },
    }),
  }
})

const request = vi.mocked(api)
const apps: App[] = []

afterEach(() => {
  apps.splice(0).forEach(app => app.unmount())
  document.body.replaceChildren()
  request.mockReset()
  layoutState.level = 'wide'
  document.documentElement.removeAttribute('data-layout')
})

function buttonWithText(root: ParentNode, text: string): HTMLButtonElement {
  const match = [...root.querySelectorAll<HTMLButtonElement>('button')]
    .find(btn => btn.textContent?.trim().includes(text))
  if (!match) throw new Error(`Button containing "${text}" not found`)
  return match
}

function setInput(el: HTMLInputElement | HTMLTextAreaElement | HTMLSelectElement, value: string) {
  el.value = value
  el.dispatchEvent(new Event(el.tagName === 'SELECT' ? 'change' : 'input', { bubbles: true }))
}

async function mountApp(demoStudioEnabled: boolean, path = '/demo/studio') {
  request.mockImplementation(async url => {
    if (url === '/v1/auth/config') {
      return {
        paired: false,
        loopbackBootstrap: false,
        refreshAvailable: false,
        oidcEnabled: false,
        oidcLoginUrl: null,
        canonicalOrigin: 'http://127.0.0.1:18760',
        demoStudioEnabled,
      }
    }
    throw new Error(`Unexpected API call: ${url}`)
  })
  const root = document.createElement('div')
  document.body.append(root)
  const router = createRouter({
    history: createMemoryHistory(),
    routes: [
      { path: '/', name: 'home', component: { render: () => null } },
      { path: '/welcome', name: 'welcome', component: { render: () => null } },
      { path: '/demo/studio', name: 'demoStudio', component: { render: () => null } },
      { path: '/knowledge', name: 'knowledge', component: { render: () => null } },
    ],
  })
  await router.push(path)
  const app = createApp(CairnApp).use(router)
  app.mount(root)
  apps.push(app)
  return { root, router }
}

async function mountStudioDirect() {
  const host = document.createElement('div')
  document.body.append(host)
  const router = createRouter({
    history: createMemoryHistory(),
    routes: [
      { path: '/welcome', name: 'welcome', component: { render: () => null } },
      { path: '/demo/studio', name: 'demoStudio', component: { render: () => null } },
    ],
  })
  await router.push('/demo/studio')
  const app = createApp(WorkspaceStudioView).use(router)
  app.mount(host)
  apps.push(app)
  await nextTick()
  return host
}

it('shows a zero-data disabled notice on /demo/studio when CAIRN_DEMO_STUDIO_ENABLED is false', async () => {
  const { root } = await mountApp(false)
  await vi.waitFor(() => expect(root.textContent).toContain('交互式演示工作台未启用'))
  expect(request).toHaveBeenCalledTimes(1)
  expect(request).toHaveBeenCalledWith('/v1/auth/config')
  expect(root.querySelector('[data-testid="open-plan-dialog"]')).toBeNull()
  expect(root.querySelector('a[href="/welcome"]')?.textContent).toContain('返回产品介绍')
})

it('mounts /demo/studio when enabled, defaults to SP metric and wide inspector selection, and only calls /v1/auth/config', async () => {
  const { root } = await mountApp(true)
  await vi.waitFor(() => expect(root.querySelector('[data-testid="open-plan-dialog"]')).toBeTruthy())
  expect(request).toHaveBeenCalledTimes(1)
  expect(request).toHaveBeenCalledWith('/v1/auth/config')
  expect(root.textContent).toContain('交互式示例工作台 · 离线演示数据')
  expect(root.querySelector('.back-link')?.textContent?.trim()).toBe('返回产品介绍')
  expect(root.querySelector('a[href="/welcome"]')).toBeTruthy()
  expect(root.querySelector('[data-studio-state="normal"]')?.getAttribute('aria-pressed')).toBe('true')
  expect(buttonWithText(root, 'SP 结算').getAttribute('aria-pressed')).toBe('true')
  expect(root.querySelector('.inspector')?.textContent).toContain('Cairn 安全边界')
  expect(root.querySelector('[data-testid="ledger-row"].selected')).toBeTruthy()
  expect(root.querySelectorAll('.kpi-card')).toHaveLength(4)
  expect(root.querySelectorAll('[data-testid="ledger-row"]').length).toBe(13)
  expect(root.querySelector('svg[aria-label*="趋势"]')).toBeTruthy()
  expect(root.querySelector('svg[aria-label*="环形图"]')).toBeTruthy()
})

it('updates KPI, default selected entry, and ledger when switching demo workspaces', async () => {
  const { root } = await mountApp(true)
  await vi.waitFor(() => expect(root.querySelector('[data-testid="open-plan-dialog"]')).toBeTruthy())
  const firstHealth = root.querySelector('.kpi-value')?.textContent
  expect(root.querySelector('h1')?.textContent).toBe('溪谷环线')
  buttonWithText(root, '路标石研发').click()
  await nextTick()
  expect(root.querySelector('h1')?.textContent).toBe('路标石研发')
  expect(root.querySelector('.kpi-value')?.textContent).not.toBe(firstHealth)
  expect(root.querySelectorAll('[data-testid="ledger-row"]').length).toBe(10)
  expect(root.querySelector('[data-testid="ledger-row"].selected')).toBeTruthy()
})

it('polishes empty and offline states with local SQLCipher cache messaging', async () => {
  const { root } = await mountApp(true)
  await vi.waitFor(() => expect(root.querySelector('[data-testid="open-plan-dialog"]')).toBeTruthy())
  root.querySelector<HTMLButtonElement>('[data-studio-state="empty"]')!.click()
  await nextTick()
  expect(root.querySelectorAll('[data-testid="ledger-row"]')).toHaveLength(0)
  expect(root.textContent).toContain('当前空间尚无内容')
  expect(buttonWithText(root, '恢复示例数据')).toBeTruthy()

  root.querySelector<HTMLButtonElement>('[data-studio-state="offline"]')!.click()
  await nextTick()
  expect(root.textContent).toContain('已保存到本机，待同步 3 项')
  expect(root.querySelectorAll('.row-sync')).toHaveLength(3)
  buttonWithText(root, '全部标记已同步').click()
  await nextTick()
  expect(root.textContent).toContain('已保存到本机，全部变更已同步')
  expect(root.querySelectorAll('.row-sync')).toHaveLength(0)

  root.querySelector<HTMLButtonElement>('[data-studio-state="normal"]')!.click()
  await nextTick()
  expect(root.querySelectorAll('[data-testid="ledger-row"]').length).toBe(13)
})

it('opens the inspector on row selection and updates KPIs with quick actions', async () => {
  const host = await mountStudioDirect()
  const row = [...host.querySelectorAll<HTMLButtonElement>('[data-testid="ledger-row"]')]
    .find(item => item.textContent?.includes('北坡岔口路标校准'))!
  row.click()
  await nextTick()
  expect(row.classList.contains('selected')).toBe(true)
  expect(host.textContent).toContain('北坡岔口路标校准')
  expect(host.textContent).toContain('Cairn 安全边界')
  expect(host.querySelector('[data-testid="inspector-review"]')).toBeTruthy()

  const before = host.querySelector('.kpi-value')?.textContent
  host.querySelector<HTMLButtonElement>('[data-testid="inspector-review"]')!.click()
  await nextTick()
  expect(host.querySelector('.kpi-value')?.textContent).not.toBe(before)
  expect(host.querySelector('.live-status')?.textContent).toContain('已标记「北坡岔口路标校准」为已复核')

  host.querySelector<HTMLButtonElement>('[data-testid="inspector-copy"]')!.click()
  await vi.waitFor(() => expect(host.querySelector('.live-status')?.textContent).toContain('已复制路径'))
  host.querySelector<HTMLButtonElement>('[data-testid="inspector-toggle"]')!.click()
  await nextTick()
  expect(host.querySelector('.live-status')?.textContent).toContain('已切换为')

  const rows = Array.from(host.querySelectorAll<HTMLButtonElement>('[data-testid="ledger-row"]'))
  rows[0].focus()
  rows[0].dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowDown', bubbles: true }))
  expect(document.activeElement).toBe(rows[1])
})

it('supports trend range/metric switching and clamped point tooltips', async () => {
  const host = await mountStudioDirect()
  expect(buttonWithText(host, 'SP 结算').getAttribute('aria-pressed')).toBe('true')
  buttonWithText(host, '30 天').click()
  await nextTick()
  expect(buttonWithText(host, '30 天').getAttribute('aria-pressed')).toBe('true')

  const point = host.querySelectorAll<SVGGElement>('[data-testid="trend-point"]')[2]
  point.dispatchEvent(new MouseEvent('mouseenter', { bubbles: true }))
  await nextTick()
  const tooltip = host.querySelector<HTMLElement>('[data-testid="trend-tooltip"]')
  expect(tooltip?.textContent).toContain('SP')
  expect(tooltip?.style.getPropertyValue('--tooltip-left')).toMatch(/^\d+\.\d+%$/)

  point.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true }))
  await nextTick()
  expect(host.querySelector('.readout')?.textContent).toContain('SP')
})

it('links the distribution chart to the ledger with a clearable filter chip', async () => {
  const host = await mountStudioDirect()
  const segment = host.querySelector<SVGCircleElement>('[data-testid="distribution-segment"][data-module="site"]')!
  segment.dispatchEvent(new MouseEvent('click', { bubbles: true }))
  await nextTick()
  const chip = host.querySelector<HTMLButtonElement>('[data-testid="chart-filter-chip"]')
  expect(chip?.textContent).toContain('静态站点')
  expect(host.querySelectorAll('[data-testid="ledger-row"]')).toHaveLength(3)
  chip!.click()
  await nextTick()
  expect(host.querySelector('[data-testid="chart-filter-chip"]')).toBeNull()
  expect(host.querySelectorAll('[data-testid="ledger-row"]')).toHaveLength(13)

  const legend = host.querySelector<HTMLButtonElement>('[data-testid="distribution-legend"][data-module="share"]')!
  legend.click()
  await nextTick()
  expect(host.querySelectorAll('[data-testid="ledger-row"]')).toHaveLength(3)
})

it('validates all three dialog tabs, jumps to the first invalid field, and returns focus on submit', async () => {
  const host = await mountStudioDirect()
  const trigger = host.querySelector<HTMLButtonElement>('[data-testid="open-plan-dialog"]')!
  trigger.click()
  await nextTick()
  const dialog = () => document.querySelector<HTMLElement>('.mock-dialog')
  expect(dialog()?.textContent).toContain('新建发布巡检')
  expect(dialog()?.querySelectorAll('[role="tabpanel"]')).toHaveLength(1)

  buttonWithText(dialog()!, '巡检与备注').click()
  await nextTick()
  dialog()!.querySelector<HTMLButtonElement>('[data-testid="plan-save"]')!.click()
  await nextTick()
  expect(dialog()!.querySelector('#studio-tab-basic')?.getAttribute('aria-selected')).toBe('true')
  const title = document.getElementById('studio-plan-title') as HTMLInputElement
  expect(title.getAttribute('aria-invalid')).toBe('true')
  expect(title.getAttribute('aria-describedby')).toBe('studio-plan-title-error')
  expect(document.getElementById('studio-plan-title-error')?.textContent).toContain('请输入巡检计划标题')
  expect(document.activeElement).toBe(title)

  setInput(title, '溪谷路线手册 r15 发布巡检')
  buttonWithText(dialog()!, '边界与校验').click()
  await nextTick()
  dialog()!.querySelector<HTMLButtonElement>('[data-testid="plan-save"]')!.click()
  await nextTick()
  const date = document.getElementById('studio-plan-targetDate') as HTMLInputElement
  expect(dialog()!.querySelector('#studio-tab-boundary')?.getAttribute('aria-selected')).toBe('true')
  expect(date.getAttribute('aria-invalid')).toBe('true')
  expect(date.getAttribute('aria-describedby')).toBe('studio-plan-targetDate-error')
  expect(document.activeElement).toBe(date)

  setInput(date, '2026-02-30')
  dialog()!.querySelector<HTMLButtonElement>('[data-testid="plan-save"]')!.click()
  await nextTick()
  expect(document.getElementById('studio-plan-targetDate-error')?.textContent).toContain('无效')

  setInput(date, '2026-06-30')
  dialog()!.querySelector<HTMLButtonElement>('[data-testid="plan-save"]')!.click()
  await nextTick()
  expect(dialog()).toBeNull()
  expect(host.querySelectorAll('[data-testid="ledger-row"]')).toHaveLength(14)
  expect(host.textContent).toContain('溪谷路线手册 r15 发布巡检')
  expect(host.textContent).toContain('巡检计划 1 项')
  expect(document.activeElement).toBe(trigger)
})

it('renders a single-column compact shell without auto-opening the overlay inspector', async () => {
  layoutState.level = 'compact'
  document.documentElement.dataset.layout = 'compact'
  const host = await mountStudioDirect()
  expect(host.querySelector('.studio')?.getAttribute('data-layout')).toBe('compact')
  const inspector = host.querySelector('.inspector')!
  expect(inspector.classList.contains('is-overlay')).toBe(true)
  expect(inspector.classList.contains('is-open')).toBe(false)
  host.querySelector<HTMLButtonElement>('[data-testid="ledger-row"]')!.click()
  await nextTick()
  expect(inspector.classList.contains('is-open')).toBe(true)
  inspector.querySelector<HTMLButtonElement>('.close-button')!.click()
  await nextTick()
  expect(inspector.classList.contains('is-open')).toBe(false)
})
