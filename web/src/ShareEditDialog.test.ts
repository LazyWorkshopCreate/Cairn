// @vitest-environment happy-dom
import { createApp, defineComponent, h, nextTick, type App } from 'vue'
import { afterEach, expect, it, vi } from 'vitest'
import ShareEditDialog from './ShareEditDialog.vue'
import { api } from './api'
import type { ShareLinkRecord } from './shared/shareTypes'

vi.mock('./api', async original => ({ ...await original<typeof import('./api')>(), api: vi.fn() }))
vi.mock('element-plus', async original => {
  const actual = await original<typeof import('element-plus')>()
  return {
    ...actual,
    ElDialog: defineComponent({
      props: ['modelValue', 'title'],
      setup(props, { slots }) {
        return () => props.modelValue
          ? h('div', { role: 'dialog', 'aria-label': props.title }, [slots.default?.(), slots.footer?.()])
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
  vi.resetAllMocks()
})

const sampleLink: ShareLinkRecord = {
  id: 'share-1',
  url: '/share/alpha-link',
  workspaceName: '溪谷知识库',
  nodeName: '路线手册.md',
  scope: 'page',
  label: '初始标签',
  createdAt: '2026-06-01T00:00:00Z',
  expiresAt: null,
  pausedAt: null,
  disabledAt: null,
  requiresCode: true,
  includeSubpages: false,
  codeVersion: 1,
}

function mount(link: ShareLinkRecord = sampleLink) {
  const host = document.createElement('div')
  document.body.append(host)
  const updated: ShareLinkRecord[] = []
  let closed = false
  const app = createApp(defineComponent({
    setup() {
      return () => h(ShareEditDialog, {
        open: true,
        link,
        onClose: () => { closed = true },
        onUpdated: (value: ShareLinkRecord) => { updated.push(value) },
      })
    },
  }))
  app.mount(host)
  apps.push(app)
  return { host, updated, isClosed: () => closed }
}

function btn(host: HTMLElement, text: string) {
  return [...host.querySelectorAll<HTMLButtonElement>('button')].find(item => item.textContent?.trim() === text)!
}

it('preserves draft across tabs, keeps Save/Cancel visible, validates C0/C1 controls and jumps focus', async () => {
  const { host, updated, isClosed } = mount()
  await nextTick()

  expect(btn(host, '保存')).toBeTruthy()
  expect(btn(host, '取消')).toBeTruthy()

  // Set invalid C1 control char on Tab 1, switch to Tab 2 and save -> jumps back to Tab 1 and focuses label.
  const label = host.querySelector<HTMLInputElement>('[data-testid="share-edit-label"]')!
  label.value = '含控制字符\u0085标签'
  label.dispatchEvent(new Event('input'))

  host.querySelector<HTMLButtonElement>('[data-testid="share-edit-tab-security"]')!.click()
  await nextTick()
  expect(btn(host, '保存')).toBeTruthy()
  expect(btn(host, '取消')).toBeTruthy()

  const setDuration = [...host.querySelectorAll<HTMLInputElement>('input[type="radio"]')]
    .find(r => r.value === 'set_duration')!
  setDuration.checked = true
  setDuration.dispatchEvent(new Event('change'))
  await nextTick()

  btn(host, '保存').click()
  await nextTick()
  expect(host.querySelector('[data-testid="share-edit-tab-basic"]')?.getAttribute('aria-selected')).toBe('true')
  expect(host.textContent).toContain('不能包含控制字符')
  expect(document.activeElement).toBe(label)
  expect(request).not.toHaveBeenCalled()

  // Fix Tab 1 label, set invalid duration on Tab 2, save from Tab 1 -> jumps to Tab 2 and focuses duration.
  label.value = '新标签'
  label.dispatchEvent(new Event('input'))
  host.querySelector<HTMLButtonElement>('[data-testid="share-edit-tab-security"]')!.click()
  await nextTick()
  const duration = host.querySelector<HTMLInputElement>('[data-testid="share-edit-duration"]')!
  duration.value = '999'
  duration.dispatchEvent(new Event('input'))
  host.querySelector<HTMLButtonElement>('[data-testid="share-edit-tab-basic"]')!.click()
  await nextTick()
  expect(label.value).toBe('新标签')

  btn(host, '保存').click()
  await nextTick()
  expect(host.querySelector('[data-testid="share-edit-tab-security"]')?.getAttribute('aria-selected')).toBe('true')
  expect(host.textContent).toContain('1 至 720 小时')
  expect(document.activeElement).toBe(duration)
  expect(request).not.toHaveBeenCalled()

  // Fix duration and rotate code -> PATCH submitted cleanly.
  duration.value = '24'
  duration.dispatchEvent(new Event('input'))
  const setCode = [...host.querySelectorAll<HTMLInputElement>('input[type="radio"]')]
    .find(r => r.value === 'set')!
  setCode.checked = true
  setCode.dispatchEvent(new Event('change'))
  await nextTick()
  const code = host.querySelector<HTMLInputElement>('[data-testid="share-edit-code"]')!
  code.value = 'new-pass-123'
  code.dispatchEvent(new Event('input'))

  request.mockResolvedValueOnce({ ...sampleLink, label: '新标签', codeVersion: 2 })
  btn(host, '保存').click()
  await vi.waitFor(() => expect(updated).toHaveLength(1))
  expect(isClosed()).toBe(true)
  const [url, options] = request.mock.calls[0]!
  expect(url).toBe('/v1/shares/share-1')
  expect(options?.method).toBe('PATCH')
  expect(JSON.parse(String(options?.body))).toEqual({
    label: '新标签',
    expiryMode: 'set_duration',
    durationHours: 24,
    accessCodeMode: 'set',
    accessCode: 'new-pass-123',
  })
})
