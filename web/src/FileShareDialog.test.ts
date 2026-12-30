// @vitest-environment happy-dom
import { createApp, h, nextTick, ref, type App } from 'vue'
import { afterEach, expect, it, vi } from 'vitest'
import FileShareDialog from './FileShareDialog.vue'
import { api } from './api'

vi.mock('./api', async original => ({ ...await original<typeof import('./api')>(), api: vi.fn() }))
vi.mock('element-plus', async original => {
  const actual = await original<typeof import('element-plus')>()
  const { defineComponent, h } = await import('vue')
  return { ...actual, ElDialog: defineComponent({
    props: ['modelValue'],
    setup(props, { slots }) {
      return () => props.modelValue ? h('div', [slots.default?.(), slots.footer?.()]) : null
    },
  }) }
})
const request = vi.mocked(api)
const apps: App[] = []

afterEach(() => {
  apps.splice(0).forEach(app => app.unmount())
  document.body.replaceChildren()
  vi.resetAllMocks()
})

async function mount(initial: unknown[] = []) {
  const host = document.createElement('div')
  document.body.append(host)
  const dialog = ref<InstanceType<typeof FileShareDialog> | null>(null)
  const app = createApp({ render: () => h(FileShareDialog, { ref: dialog }) })
  app.mount(host)
  apps.push(app)
  request.mockResolvedValueOnce(initial)
  await dialog.value!.show(null, '20000000-0000-4000-8000-000000000002', '研究工作空间')
  await vi.waitFor(() => expect(host.textContent).toContain('新建分享'))
  return { host, dialog }
}

function button(host: HTMLElement, text: string) {
  return [...host.querySelectorAll<HTMLButtonElement>('button')].find(item => item.textContent === text)!
}

it('submits an optional label on create and renders non-empty labels', async () => {
  const { host } = await mount()
  const label = host.querySelector<HTMLInputElement>('.file-share-form input[maxlength="80"]')!
  expect(label).not.toBeNull()
  label.value = '  周报对外预览  '
  label.dispatchEvent(new Event('input'))
  request.mockResolvedValueOnce({
    id: 's-new', url: '/share/new-link', createdAt: '2026-06-01T00:00:00Z', expiresAt: null,
    pausedAt: null, disabledAt: null, requiresCode: false, includeSubpages: true,
    label: '周报对外预览', codeVersion: 1, updatedAt: null,
  })
  button(host, '创建链接').click()
  await vi.waitFor(() => expect(request).toHaveBeenCalledWith(
    '/v1/workspaces/20000000-0000-4000-8000-000000000002/shares',
    expect.objectContaining({ method: 'POST' }),
  ))
  const body = JSON.parse(String(request.mock.calls.at(-1)![1]!.body))
  expect(body).toEqual({ accessCode: null, durationHours: 168, includeSubpages: true, label: '周报对外预览' })
  await vi.waitFor(() => expect(host.textContent).toContain('周报对外预览'))
  expect(label.value).toBe('')
})

it('edits an enabled link with workspaceName context and updates row in place', async () => {
  const { host } = await mount([
    { id: 's-1', url: '/share/one-link', createdAt: '2026-06-01T00:00:00Z', expiresAt: null,
      pausedAt: null, disabledAt: null, requiresCode: true, includeSubpages: true,
      label: '旧备注', codeVersion: 1 },
    { id: 's-2', url: '/share/two-link', createdAt: '2026-06-01T00:00:00Z', expiresAt: null,
      pausedAt: null, disabledAt: '2026-06-02T00:00:00Z', requiresCode: false, includeSubpages: true,
      label: '', codeVersion: 1 },
  ])
  await vi.waitFor(() => expect(host.textContent).toContain('旧备注'))
  button(host, '编辑').click()
  await nextTick()
  expect(host.textContent).toContain('研究工作空间')
  const label = host.querySelector<HTMLInputElement>('[data-testid="share-edit-label"]')!
  expect(label.value).toBe('旧备注')
  label.value = '新备注'
  label.dispatchEvent(new Event('input'))
  request.mockImplementationOnce(async (_path, options) => ({
    id: 's-1', url: '/share/one-link', createdAt: '2026-06-01T00:00:00Z', expiresAt: null,
    pausedAt: null, disabledAt: null, requiresCode: false, includeSubpages: true,
    label: JSON.parse(String(options!.body)).label, codeVersion: 2,
  }))
  button(host, '保存').click()
  await vi.waitFor(() => expect(host.textContent).toContain('新备注'))
  expect(host.textContent).not.toContain('旧备注')
  expect(host.textContent).toContain('无需密码')
  expect(request).toHaveBeenCalledWith('/v1/shares/s-1', expect.objectContaining({ method: 'PATCH' }))
})
