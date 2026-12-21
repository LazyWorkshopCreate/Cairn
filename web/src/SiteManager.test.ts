import { createApp, h, nextTick, ref, type App } from 'vue'
import { afterEach, expect, it, vi } from 'vitest'
import SiteManager from './SiteManager.vue'
import { api, ApiError, raw } from './api'

vi.mock('./api', async original => ({ ...await original<typeof import('./api')>(), api: vi.fn(), raw: vi.fn() }))
vi.mock('./dialog', () => ({ confirmAction: vi.fn(async () => true) }))
const agentMock = vi.hoisted(() => ({
  saveDraft: vi.fn(async () => true),
  validateDraft: vi.fn(() => true),
  focusEditor: vi.fn(),
}))
vi.mock('./AgentInstructionsSection.vue', () => ({ default: { methods: agentMock, render: () => null } }))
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

const apiMock = vi.mocked(api)
const rawMock = vi.mocked(raw)
const apps: App[] = []

afterEach(() => {
  apps.splice(0).forEach(app => app.unmount())
  document.body.replaceChildren()
  vi.resetAllMocks()
})

async function mount({ isPublic = true, publicLinksOnly = isPublic }: {
  isPublic?: boolean; publicLinksOnly?: boolean
} = {}) {
  let site = {
    id: 'site', title: 'Original', description: '', tags: [], metadataVersion: 1, role: 4,
    isPublic, publicLinksOnly, currentReleaseId: 'r2',
    cspPolicy: { allowWasm: false, allowWorkers: false, allowSelfFrames: false, scriptOrigins: [], connectOrigins: [] },
    customSubdomain: 'former', wildcardEnabled: true,
  }
  const calls: [string, string, unknown][] = []
  apiMock.mockImplementation(async (url, init) => {
    if (url === '/v1/sites/site') return structuredClone(site)
    if (url.endsWith('/releases')) return ['r2', 'r1'].map(id => ({ id, createdAt: '2026-06-01', fileCount: 1 }))
    if (url.endsWith('/index')) return { securityScan: {}, tags: [] }
    if (url.endsWith('/public-links') && !init?.method) return []
    const tag = new Headers(init?.headers).get('If-Match') ?? ''
    const body = JSON.parse(String(init?.body ?? '{}'))
    calls.push([url, tag, body])
    if (url.endsWith('/public-links') && init?.method === 'POST') return {}
    if (url.endsWith('/sharing') && init?.method === 'PUT') {
      site = { ...site, isPublic: body.enabled, publicLinksOnly: body.enabled, metadataVersion: site.metadataVersion + 1 }
      return {}
    }
    if (tag !== `"m${site.metadataVersion}"`) throw new ApiError(412, 'Conflict', 'revision_conflict')
    let updated
    if (url.endsWith('/metadata')) updated = body
    else if (url.endsWith('/csp-policy')) updated = { cspPolicy: body }
    else if (url.endsWith('/visibility')) updated = { isPublic: body.isPublic, publicLinksOnly: false }
    else if (url.endsWith('/custom-subdomain')) updated = { customSubdomain: body.subdomain }
    else throw new Error('Unexpected site request: ' + url)
    site = { ...site, ...updated, metadataVersion: site.metadataVersion + 1 }
    return { ...updated, metadataVersion: site.metadataVersion }
  })
  rawMock.mockImplementation(async url => {
    site = { ...site, currentReleaseId: url.endsWith('/restore') ? 'r1' : 'r3' }
    return new Response(null, { status: 200 })
  })

  const host = document.createElement('div')
  document.body.append(host)
  const manager = ref<InstanceType<typeof SiteManager>>()
  const app = createApp({ render: () => h(SiteManager, { ref: manager, trigger: false }) })
  app.mount(host)
  apps.push(app)
  await manager.value!.openFor('site')
  await nextTick()

  const findButton = (value: string) => Array.from(host.querySelectorAll('button'))
    .find(item => item.textContent?.trim() === value)
  async function click(value: string) {
    const button = findButton(value)
    expect(button).toBeDefined()
    button!.click()
    await nextTick()
  }
  function input(selector: string, value?: string) {
    const control = host.querySelector<HTMLInputElement>(selector)!
    if (value !== undefined) {
      control.value = value
      control.dispatchEvent(new Event('input', { bubbles: true }))
    }
    return control
  }
  async function publish() {
    await click('发布与历史版本')
    const upload = input('input[type=file]')
    Object.defineProperty(upload, 'files', { value: [new File(['<h1>Site</h1>'], 'index.html')] })
    upload.dispatchEvent(new Event('change'))
    await vi.waitFor(() => expect(host.textContent).toContain('新版本已发布'))
  }
  async function editMetadataAndCsp() {
    await click('基本信息')
    input('#site-title', 'Local')
    await click('浏览器与外联')
    input('input[type=checkbox]').click()
    await click('公开访问')
  }
  async function createLink() {
    host.querySelector('form.site-link-form')!.dispatchEvent(new Event('submit', { cancelable: true }))
    await vi.waitFor(() => expect(host.textContent).toContain('公开短链接已生成'))
  }
  return {
    host, click, findButton, input, publish, editMetadataAndCsp, createLink, calls, current: () => site,
    remote: (changes: Partial<typeof site> = { title: 'Remote' }) => {
      site = { ...site, ...changes, metadataVersion: site.metadataVersion + 1 }
    },
  }
}

it('keeps all three drafts through publish, restore and short-link refresh, then saves sequentially', async () => {
  const { host, click, input, publish, calls, current } = await mount()
  input('#site-title', 'Local')
  await click('浏览器与外联')
  input('input[type=checkbox]').click()
  await click('公开访问')
  const subdomain = '[aria-label="自定义子域前缀"]'
  input(subdomain, 'next-domain')
  await publish()
  await click('回滚到此版本')
  await vi.waitFor(() => expect(host.textContent).toContain('已回退到所选版本'))
  await click('公开访问')
  host.querySelector('form.site-link-form')!.dispatchEvent(new Event('submit', { cancelable: true }))
  await vi.waitFor(() => expect(host.textContent).toContain('公开短链接已生成'))
  expect(input(subdomain).value).toBe('next-domain')
  await click('基本信息')
  expect(input('#site-title').value).toBe('Local')
  await click('浏览器与外联')
  expect(input('input[type=checkbox]').checked).toBe(true)
  await click('保存')
  await vi.waitFor(() => expect(host.textContent).toContain('站点设置已保存'))
  expect(calls.map(([url, tag]) => [url.split('/').at(-1), tag])).toEqual([
    ['public-links', ''], ['metadata', '"m1"'], ['csp-policy', '"m2"'],
  ])
  expect(current().title).toBe('Local')
  expect(current().cspPolicy.allowWasm).toBe(true)
  await click('公开访问')
  expect(input(subdomain).value).toBe('next-domain')
})

it('saves dirty metadata and CSP after enabling a private site’s first short link', async () => {
  const { host, click, editMetadataAndCsp, createLink, calls, current } = await mount({ isPublic: false })
  await editMetadataAndCsp()
  await click('公开短链接')
  await createLink()
  expect(current()).toMatchObject({ metadataVersion: 2, isPublic: true, publicLinksOnly: true, title: 'Original' })
  expect(host.querySelector('[role=alert]')).toBeNull()
  await click('保存')
  await vi.waitFor(() => expect(host.textContent).toContain('站点设置已保存'))
  expect(calls).toEqual([
    ['/v1/sites/site/sharing', '', expect.objectContaining({ enabled: true })],
    ['/v1/sites/site/metadata', '"m2"', expect.objectContaining({ title: 'Local' })],
    ['/v1/sites/site/csp-policy', '"m3"', expect.objectContaining({ allowWasm: true })],
  ])
  expect(current()).toMatchObject({ title: 'Local', cspPolicy: { allowWasm: true } })
})

it.each([
  ['visibility', '已开启直接公开访问'],
  ['custom-subdomain', '自定义子域已保存'],
  ['sharing', '公开访问已关闭'],
])('saves both drafts after a local %s update', async (action, feedback) => {
  const { host, click, input, editMetadataAndCsp, calls, current } = await mount({ publicLinksOnly: action !== 'custom-subdomain' })
  await editMetadataAndCsp()
  if (action === 'visibility') await click('直接公开')
  else if (action === 'sharing') await click('关闭公开访问')
  else {
    input('[aria-label="自定义子域前缀"]', 'next-domain')
    await click('保存子域')
  }
  await vi.waitFor(() => expect(host.textContent).toContain(feedback))
  expect(host.querySelector('[role=alert]')).toBeNull()
  await click('保存')
  await vi.waitFor(() => expect(host.textContent).toContain('站点设置已保存'))
  expect(calls).toEqual([
    [`/v1/sites/site/${action}`, action === 'sharing' ? '' : '"m1"', expect.any(Object)],
    ['/v1/sites/site/metadata', '"m2"', expect.objectContaining({ title: 'Local' })],
    ['/v1/sites/site/csp-policy', '"m3"', expect.objectContaining({ allowWasm: true })],
  ])
  expect(current()).toMatchObject({ title: 'Local', cspPolicy: { allowWasm: true } })
})

it.each(['discard', 'keep'])('requires explicit reconciliation to %s drafts after an intervening remote edit', async action => {
  const { host, click, findButton, input, editMetadataAndCsp, createLink, calls, current, remote } = await mount({ isPublic: false })
  await editMetadataAndCsp()
  await click('公开短链接')
  remote({ title: 'Remote', description: 'Server description', cspPolicy: { ...current().cspPolicy, allowWorkers: true } })
  await createLink()
  expect(current().metadataVersion).toBe(3)
  const conflict = host.querySelector('[role=alert]')!
  expect(conflict.textContent).toContain('其他操作已更新站点配置')
  expect(Array.from(conflict.querySelectorAll('dd'), item => item.textContent)).toEqual([
    'Remote', 'Server description', '无', '否', '是', '否', '无', '无',
  ])
  await click('保存')
  await vi.waitFor(() => expect(host.textContent).toContain('站点配置已被其他操作更新'))
  expect(calls.slice(1)).toEqual([['/v1/sites/site/metadata', '"m1"', expect.any(Object)]])
  expect(current()).toMatchObject({ title: 'Remote', cspPolicy: { allowWasm: false, allowWorkers: true } })

  if (action === 'discard') {
    await click('放弃冲突草稿并载入服务器配置')
    await click('基本信息')
    expect(input('#site-title').value).toBe('Remote')
    await click('浏览器与外联')
    expect(input('input[type=checkbox]').checked).toBe(false)
    expect(findButton('保存')?.disabled).toBe(true)
    expect(calls).toHaveLength(2)
  } else {
    await click('保留本地草稿并基于最新版本继续保存')
    expect(calls).toHaveLength(2)
    await click('基本信息')
    expect(input('#site-title').value).toBe('Local')
    await click('浏览器与外联')
    expect(input('input[type=checkbox]').checked).toBe(true)
    await click('保存')
    await vi.waitFor(() => expect(host.textContent).toContain('站点设置已保存'))
    expect(calls.slice(2)).toEqual([
      ['/v1/sites/site/metadata', '"m3"', expect.objectContaining({ title: 'Local' })],
      ['/v1/sites/site/csp-policy', '"m4"', expect.objectContaining({ allowWasm: true, allowWorkers: false })],
    ])
    expect(current()).toMatchObject({ title: 'Local', cspPolicy: { allowWasm: true, allowWorkers: false } })
  }
  expect(host.querySelector('[role=alert]')).toBeNull()
})

it('requires reconciliation after an unexplained version bump even when metadata and CSP still match', async () => {
  const { host, click, editMetadataAndCsp, createLink, calls, current, remote } = await mount({ isPublic: false })
  await editMetadataAndCsp()
  await click('公开短链接')
  remote({})
  await createLink()
  expect(current().metadataVersion).toBe(3)
  expect(host.querySelector('[role=alert]')?.textContent).toContain('其他操作已更新站点配置')
  await click('保存')
  await vi.waitFor(() => expect(host.textContent).toContain('站点配置已被其他操作更新'))
  expect(calls[1]).toEqual(['/v1/sites/site/metadata', '"m1"', expect.any(Object)])
})

it.each(['metadata', 'csp-policy'])('preserves a stale %s validator through an unrelated refresh', async kind => {
  const { host, click, input, publish, calls, current, remote } = await mount()
  if (kind === 'metadata') input('#site-title', 'Local')
  else {
    await click('浏览器与外联')
    input('input[type=checkbox]').click()
  }
  remote()
  await publish()
  expect(host.textContent).toContain('其他操作已更新站点配置')
  await click('保存')
  await vi.waitFor(() => expect(host.textContent).toContain('站点配置已被其他操作更新'))
  expect(calls).toEqual([[expect.stringContaining('/' + kind), '"m1"', expect.any(Object)]])
  expect(current().title).toBe('Remote')
  expect(current().cspPolicy.allowWasm).toBe(false)
  await click('放弃冲突草稿并载入服务器配置')
  await click('基本信息')
  expect(input('#site-title').value).toBe('Remote')
})

it('does not chain a newer metadata write onto a stale CSP draft', async () => {
  const { host, click, input, publish, calls, current, remote } = await mount()
  await click('浏览器与外联')
  input('input[type=checkbox]').click()
  remote()
  await publish()
  await click('基本信息')
  input('#site-title', 'From new version')
  await click('保存')
  await vi.waitFor(() => expect(host.textContent).toContain('站点配置已被其他操作更新'))
  expect(calls.map(([, tag]) => tag)).toEqual(['"m2"', '"m1"'])
  expect(current().title).toBe('From new version')
  expect(current().cspPolicy.allowWasm).toBe(false)
})

it('validates agent rules before mutating metadata or CSP and focuses the editor on failure', async () => {
  agentMock.validateDraft.mockReturnValueOnce(false)
  const { host, click, input, calls } = await mount()
  input('#site-title', 'Changed')
  await nextTick()
  await click('保存')
  await vi.waitFor(() => {
    expect(host.querySelector('[role="tab"].active')?.textContent).toContain('Agent')
    expect(agentMock.focusEditor).toHaveBeenCalledTimes(1)
  })
  expect(calls).toHaveLength(0)
})
