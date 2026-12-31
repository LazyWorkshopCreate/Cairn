import { createApp, h, nextTick, provide, ref, type App } from 'vue'
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import VaultPanel from './VaultPanel.vue'
import { trustedOrigin, useVaultSession, vaultKey } from './session'

const id = crypto.randomUUID()
const note = crypto.randomUUID()
const handle = crypto.randomUUID()
const phrase = crypto.randomUUID()
const value = crypto.randomUUID()
const item = { id, type: 'password', title: '合成条目', fields: ['password'], version: 3, revision: 7,
  state: 'active', tags: ['合成标签'], folder: '合成目录' }
const at = (ms: number) => new Date(Date.now() + ms).toISOString()
const lease = () => ({ handle, idleExpiresAt: at(300000), expiresAt: at(900000), confirmedUntil: at(120000) })
const handlers = new Map<string, () => Response | Promise<Response>>()
const calls: { path: string; method: string; headers: Headers; body?: any }[] = []
const clip = vi.fn()
const endpoint = '/items/' + id
const field = endpoint + '/field-actions'
const links = '/notes/' + note + '/links'
const panel = ref('settings')
let app: App
function mount() {
  const host = document.createElement('div')
  document.body.append(host)
  app = createApp({
    setup() {
      provide(vaultKey, useVaultSession())
      return () => panel.value ? h(VaultPanel, { key: panel.value, noteId: panel.value === 'note' ? note : undefined }) : null
    },
  })
  app.mount(host)
}
function reply(path: string, data: unknown, status = 200) {
  handlers.set(path, () => Response.json(data, { status }))
}
function button(name: string) {
  const result = Array.from(document.querySelectorAll('button')).find(b => b.textContent?.trim() === name)
  if (!result) throw new Error('未找到按钮 ' + name)
  return result
}
function fill(selector: string, text: string) {
  const input = document.querySelector<HTMLInputElement>(selector)!
  input.value = text
  input.dispatchEvent(new Event('input', { bubbles: true }))
}
async function flush() {
  await vi.advanceTimersByTimeAsync(0)
  await nextTick()
}
async function click(name: string) {
  button(name).click()
  await flush()
}
async function unlock() {
  mount()
  await flush()
  fill('input[type=password]', phrase)
  await click('解锁')
}
async function detail() {
  await unlock()
  document.querySelector<HTMLButtonElement>('.vault-entry')!.click()
  await flush()
}
beforeEach(() => {
  vi.useFakeTimers()
  panel.value = 'settings'
  vi.stubGlobal('isSecureContext', true)
  vi.spyOn(navigator, 'clipboard', 'get').mockReturnValue({ writeText: clip } as unknown as Clipboard)
  vi.stubGlobal('fetch', async (url: string, init: RequestInit) => {
    if (url === '/v1/auth/csrf') return Response.json({ csrfToken: 'synthetic' })
    const path = url.replace(/^\/v1\/vault/, '')
    calls.push({ path, method: init.method!, headers: new Headers(init.headers), body: init.body && JSON.parse(String(init.body)) })
    const respond = handlers.get(path)
    if (!respond) return Response.json({}, { status: 404 })
    return respond()
  })
  reply('/status', { state: 'enabled', unlocked: false })
  reply('/unlock', lease())
  reply('/items/search', { items: [item], total: 1 })
  reply(endpoint, item)
  reply(field, { value, expiresAt: at(20000) })
  reply(links, [{ itemId: id, available: true, title: item.title }])
  handlers.set('/lock', () => new Response(null, { status: 204 }))
})
afterEach(async () => {
  app?.unmount()
  await flush()
  document.body.replaceChildren()
  vi.restoreAllMocks()
  vi.useRealTimers()
  vi.unstubAllGlobals()
  clip.mockReset()
  calls.length = 0
  handlers.clear()
})

it('rejects remote HTTP and keeps setup identifiers and passphrases out of URLs', async () => {
  expect(trustedOrigin(new URL('http://192.168.1.1'))).toBe(false)
  expect(trustedOrigin(new URL('http://[::1]'))).toBe(true)
  reply('/status', { state: 'uninitialized', unlocked: false })
  const intentId = crypto.randomUUID()
  reply('/setup-intents', { intentId, expiresAt: at(600000) })
  reply('/enable', lease())
  mount()
  await flush()
  await click('申请操作编号')
  expect(document.body.textContent).toContain('vault-setup ' + intentId)
  const inputs = document.querySelectorAll<HTMLInputElement>('input')
  inputs.forEach((input, index) => {
    input.value = index ? phrase : value
    input.dispatchEvent(new Event('input'))
  })
  await click('启用机密库')
  expect(calls.map(c => c.path)).toEqual(['/status', '/setup-intents', '/enable', '/items/search'])
  expect(calls[2].body).toEqual({ intentId, code: value, passphrase: phrase })
  expect(calls[2].headers.get('X-CSRF-TOKEN')).toBe('synthetic')
  expect(calls[3].headers.get('X-Vault-Session')).toBe(handle)
})
it('only reveals on demand, hides at 20 seconds and on visibility changes', async () => {
  await detail()
  expect(calls.map(c => c.path)).not.toContain(field)
  await click('显示')
  expect(calls.at(-1)?.body).toEqual({ field: 'password', version: 3, action: 'reveal' })
  expect(document.body.textContent).toContain(value)
  await vi.advanceTimersByTimeAsync(20000)
  expect(document.body.textContent).not.toContain(value)
  reply(field, { value, expiresAt: at(20000) })
  await click('显示')
  document.dispatchEvent(new Event('visibilitychange'))
  await flush()
  expect(document.body.textContent).not.toContain(value)
})
it('uses a single extra clipboard gesture without another field request or plaintext display', async () => {
  clip.mockRejectedValue(new Error('denied'))
  await detail()
  await click('复制')
  expect(document.body.textContent).not.toContain(value)
  await click('再次点击以复制')
  expect(clip).toHaveBeenCalledTimes(2)
  expect(calls.filter(c => c.path === field)).toHaveLength(1)
  expect(document.body.textContent).toContain('浏览器拒绝复制')
  expect(document.body.textContent).not.toContain(value)
})
it('requires explicit action after two-minute confirmation and clears on idle expiry', async () => {
  await detail()
  await vi.advanceTimersByTimeAsync(120000)
  await click('复制')
  expect(calls.map(c => c.path)).not.toContain(field)
  reply('/confirm', { state: 'enabled', unlocked: true, ...lease() })
  fill('input[type=password]', phrase)
  await click('重验口令')
  expect(clip).not.toHaveBeenCalled()
  reply(field, { value, expiresAt: at(20000) })
  await click('复制')
  expect(clip).toHaveBeenCalledWith(value)
  await vi.advanceTimersByTimeAsync(300000)
  expect(document.body.textContent).not.toContain(item.title)
  expect(document.body.textContent).toContain('授权已过期')
})
it('never extends absolute expiry by subsequent actions', async () => {
  await unlock()
  for (let i = 0; i < 4; i++) {
    await vi.advanceTimersByTimeAsync(210000)
    await click('查找')
  }
  await vi.advanceTimersByTimeAsync(60000)
  expect(document.body.textContent).not.toContain(item.title)
  expect(document.body.textContent).toContain('授权已过期')
})
it('shares only a tab lease between entrances, cancels late copies and locks both', async () => {
  await detail()
  let respond!: (response: Response) => void
  const response = new Promise<Response>(resolve => { respond = resolve })
  handlers.set(field, () => response)
  await click('复制')
  reply('/status', { state: 'enabled', unlocked: true, ...lease() })
  panel.value = 'note'
  await flush()
  respond(Response.json({ value, expiresAt: at(20000) }))
  await flush()
  expect(clip).not.toHaveBeenCalled()
  expect(calls.filter(c => c.path === '/unlock')).toHaveLength(1)
  expect(calls.at(-1)?.path).toBe(links)
  expect(calls.at(-1)?.headers.get('X-Vault-Session')).toBe(handle)
  await click('打开')
  expect(calls.at(-1)?.path).toBe(endpoint)
  await click('锁定此标签页')
  expect(document.body.textContent).not.toContain(item.title)
  expect(calls.at(-1)?.path).toBe('/lock')
  reply('/status', { state: 'enabled', unlocked: false })
  panel.value = 'settings'
  await flush()
  expect(document.body.textContent).toContain('本页已锁')
  expect(calls.at(-1)?.headers.has('X-Vault-Session')).toBe(false)
})
it('does not query links from a locked sidebar', async () => {
  panel.value = 'note'
  mount()
  await flush()
  expect(calls).toHaveLength(0)
  await click('解锁')
  expect(calls.map(c => c.path)).toEqual(['/status'])
})
it('uses revision, keeps untouched fields absent and surfaces conflict without replay', async () => {
  await detail()
  await click('编辑')
  expect(document.querySelector('input[type=password]')).toBeNull()
  await click('组织')
  fill('[data-input=folder]', '新目录')
  reply(endpoint, { code: 'version_conflict' }, 412)
  await click('保存')
  const mutation = calls.at(-1)!
  expect(mutation.method).toBe('PATCH')
  expect(mutation.headers.get('If-Match')).toBe('"7"')
  expect(mutation.headers.has('Idempotency-Key')).toBe(true)
  expect(mutation.body.fields).toEqual({})
  expect(mutation.body.folder).toBe('新目录')
  expect(document.body.textContent).toContain('未覆盖')
})
it('clears metadata and draft after offline or missing key', async () => {
  await unlock()
  await click('新建条目')
  await click('组织')
  await click('保存')
  expect(document.activeElement?.getAttribute('data-input')).toBe('title')
  fill('[data-input=title]', item.title)
  fill('input[type=password]', value)
  window.dispatchEvent(new Event('offline'))
  await flush()
  expect(document.querySelector('input')).toBeNull()
  reply('/status', { code: 'vault_unavailable' }, 503)
  await click('重新连接')
  expect(document.body.textContent).toContain('钥槽')
  expect(document.body.textContent).not.toContain(item.title)
})
it.each(['password', 'token', 'text'])('saves %s with only the selected fields across editor tabs', async type => {
  await unlock()
  await click('新建条目')
  fill('[data-input=title]', item.title)
  const select = document.querySelector('select')!
  select.value = type
  select.dispatchEvent(new Event('change'))
  await flush()
  const paddedValue = ' ' + value + '  '
  fill('[data-input=' + type + ']', paddedValue)
  await click('组织')
  fill('[data-input=tags]', '合成标签，合成标签')
  reply('/items', { itemId: id, revision: 1, version: 1 })
  await click('保存')
  const create = calls.find(c => c.path === '/items')!
  expect(create.body).toEqual({ type, title: item.title, fields: { [type]: paddedValue }, folder: '', tags: item.tags })
  expect(create.headers.has('If-Match')).toBe(false)
  expect(create.headers.has('Idempotency-Key')).toBe(true)
  expect(document.body.textContent).toContain('已保存')
  expect(document.body.textContent).not.toContain(value)
})
it('queries a lost write receipt without replaying the change', async () => {
  await detail()
  await click('移入回收站')
  handlers.set(endpoint, () => {
    const key = calls.at(-1)!.headers.get('Idempotency-Key')
    reply('/receipts/' + key, { action: 'delete', itemId: id })
    throw new TypeError('connection lost')
  })
  await click('确认移入回收站')
  expect(calls.filter(c => c.method === 'DELETE')).toHaveLength(1)
  expect(calls.at(-2)?.path).toMatch(/^\/receipts\/[\da-f-]{36}$/)
  expect(document.body.textContent).toContain('已移入回收站')
})
it('requires a version-specific challenge and passphrase before promoting', async () => {
  await detail()
  const challengeId = crypto.randomUUID()
  reply(endpoint + '/versions', [{ version: 3, createdAt: at(0) }, { version: 1, createdAt: at(-10000) }])
  reply('/challenges', { challengeId, expiresAt: at(60000) })
  await click('版本记录')
  await click('前滚为新版本')
  expect(calls.at(-1)?.body).toEqual({ action: 'promote', itemId: id, revision: 7, version: 1 })
  const path = endpoint + '/versions/1/promote'
  reply(path, { itemId: id, version: 4 })
  fill('input[type=password]', phrase)
  await click('确认前滚为新版本')
  const promote = calls.find(c => c.path === path)!
  expect(promote.headers.get('If-Match')).toBe('"7"')
  expect(promote.body).toEqual({ challengeId, passphrase: phrase })
  expect(document.body.textContent).toContain('操作已完成')
})
it('disables and re-enables in place with revision and shows a value-free version diff', async () => {
  await detail()
  reply(endpoint + '/disable', { action: 'disable_item', itemId: id, version: 3, revision: 8, state: 'active' })
  reply('/items/search', { items: [{ ...item, disabledAt: at(0) }], total: 1 })
  await click('停用')
  const disable = calls.find(c => c.path === endpoint + '/disable')!
  expect(disable.method).toBe('POST')
  expect(disable.headers.get('If-Match')).toBe('"7"')
  expect(disable.headers.has('Idempotency-Key')).toBe(true)
  expect(document.body.textContent).toContain('已停用，后台摘要授权已撤销')
  reply(endpoint, { ...item, revision: 8, disabledAt: at(0) })
  document.querySelector<HTMLButtonElement>('.vault-entry')!.click()
  await flush()
  expect(document.body.textContent).toContain('后台摘要不能使用此条目')
  reply(endpoint + '/enable', { action: 'enable_item', itemId: id, version: 3, revision: 9, state: 'active' })
  await click('重新启用')
  expect(calls.find(c => c.path === endpoint + '/enable')!.headers.get('If-Match')).toBe('"8"')

  document.querySelector<HTMLButtonElement>('.vault-entry')!.click()
  await flush()
  reply(endpoint + '/versions', [{ version: 3, createdAt: at(0) }, { version: 1, createdAt: at(-10000) }])
  reply(endpoint + '/versions/1/diff', { baseVersion: 1, targetVersion: 3, fields: [
    { field: 'title', status: 'unchanged' }, { field: 'password', status: 'changed' }, { field: 'url', status: 'added' }] })
  await click('版本记录')
  await click('与当前版对比')
  expect(calls.at(-1)).toMatchObject({ path: endpoint + '/versions/1/diff', method: 'GET' })
  expect(document.body.textContent).toContain('第 1 版 → 第 3 版')
  expect(document.body.textContent).toMatch(/密码\s*已变更/)
  expect(document.body.textContent).toMatch(/登录地址\s*新增/)
  expect(document.body.textContent).not.toContain(value)
})
it('links and unlinks only through the private path and hides unavailable titles', async () => {
  panel.value = 'note'
  reply(links, [])
  mount()
  await flush()
  await click('解锁')
  fill('input[type=password]', phrase)
  await click('解锁')
  await click('添加关联')
  const path = links + '/' + id
  reply(path, { itemId: id })
  reply(links, [{ itemId: id, available: false, title: item.title }])
  document.querySelector<HTMLButtonElement>('.vault-entry')!.click()
  await flush()
  expect(document.body.textContent).toContain('条目不可用')
  expect(document.body.textContent).not.toContain(item.title)
  await click('解除')
  await click('确认解除')
  const writes = calls.filter(c => c.path === path)
  expect(writes.map(c => c.method)).toEqual(['PUT', 'DELETE'])
  expect(writes.every(c => c.headers.has('Idempotency-Key') && !c.headers.has('If-Match') && !c.body)).toBe(true)
})
it('clears a pending clipboard gesture on pagehide and status denial', async () => {
  clip.mockRejectedValue(new Error('denied'))
  await detail()
  await click('复制')
  expect(document.body.textContent).toContain('再次点击')
  reply('/status', { state: 'enabled', unlocked: false })
  document.dispatchEvent(new Event('visibilitychange'))
  await flush()
  expect(document.body.textContent).not.toContain('再次点击')
  expect(document.body.textContent).not.toContain(item.title)
  fill('input[type=password]', phrase)
  await click('解锁')
  window.dispatchEvent(new Event('pagehide'))
  await flush()
  expect(calls.at(-1)?.path).toBe('/lock')
  expect(document.body.textContent).not.toContain(item.title)
})

const consumer = '/consumers/deepseek'
const disabled = { source: 'Disabled', generation: 4, legacyConfigured: true, grant: null }
const challengeId = crypto.randomUUID()
const workspaceId = crypto.randomUUID()
const siteId = crypto.randomUUID()

async function grantForm(scope: 'workspace' | 'site') {
  reply(endpoint, { ...item, type: 'token', fields: ['token'] })
  reply(consumer, disabled)
  reply('/v1/workspaces', { workspaces: [{ id: workspaceId, name: '合成空间' }] })
  reply('/v1/sites', [{ id: siteId, title: '合成站点' }])
  reply('/challenges', { challengeId, expiresAt: at(60000) })
  await detail()
  await click('授权后台摘要')
  const select = document.querySelector('select')!
  select.selectedIndex = scope === 'workspace' ? 1 : 2
  select.dispatchEvent(new Event('change'))
  await flush()
  await click('核对授权')
}
it.each(['workspace', 'site'] as const)('binds consent to one %s, exact version and budget without requesting values', async scope => {
  await grantForm(scope)
  const intent = { action: 'grant', generation: 4, itemId: id, version: 3,
    ...(scope === 'workspace' ? { workspaceId } : { siteId }), durationMinutes: 60, uses: 1 }
  expect(calls.at(-1)?.body).toEqual(intent)
  expect(document.body.textContent).toContain('POST https://api.deepseek.com/chat/completions')
  expect(document.body.textContent).toContain('摘要、标签和内容安全判定')
  expect(document.body.textContent).toContain(scope === 'workspace' ? '合成空间' : '合成站点')
  expect(calls.filter(c => c.path.startsWith('/v1/')).every(c => !c.headers.has('X-Vault-Session'))).toBe(true)
  handlers.set(consumer + '/grants', () => new Response(null, { status: 204 }))
  reply(consumer, { source: 'VaultManaged', generation: 5, grant: { ...intent, status: 'active', remaining: 1, expiresAt: at(2000) } })
  fill('input[type=password]', phrase)
  await click('确认授权并切换来源')
  const write = calls.at(-2)!
  expect(write.path).toBe(consumer + '/grants')
  expect(write.body).toEqual({ ...intent, challengeId, passphrase: phrase })
  expect(write.headers.has('Idempotency-Key')).toBe(false)
  expect(write.headers.has('If-Match')).toBe(false)
  expect(calls.some(c => c.path === field)).toBe(false)
  expect(calls.at(-1)?.path).toBe(consumer)
  expect(document.body.textContent).toContain('库授权 · 有效')
  await vi.advanceTimersByTimeAsync(2000)
  expect(document.body.textContent).toContain('库授权 · 已到期')
})
it('discards an expired confirmation and drops the grant draft on navigation', async () => {
  await grantForm('site')
  fill('input[type=password]', phrase)
  await vi.advanceTimersByTimeAsync(60000)
  expect(document.body.textContent).toContain('确认已过期')
  expect(document.querySelector('input[type=password]')).toBeNull()
  expect(calls.some(c => c.path === consumer + '/grants')).toBe(false)
  panel.value = ''
  await flush()
  expect(document.body.textContent).not.toContain('合成站点')
})
it.each([409, 428])('refreshes after %i without replaying or falling back', async status => {
  await grantForm('workspace')
  reply(consumer + '/grants', { code: status === 409 ? 'state_conflict' : 'confirmation_required' }, status)
  reply(consumer, { ...disabled, generation: 5 })
  fill('input[type=password]', phrase)
  await click('确认授权并切换来源')
  expect(calls.at(-1)?.path).toBe(consumer)
  expect(document.body.textContent).toContain('已刷新来源')
  expect(document.querySelector('input[type=password]')).toBeNull()
  expect(calls.filter(c => c.path === consumer + '/grants')).toHaveLength(1)
  expect(calls.some(c => c.path === consumer + '/source')).toBe(false)
})
it('grants a paired CLI device for a chosen duration after a passphrase challenge and revokes it', async () => {
  const device = crypto.randomUUID()
  const grantId = crypto.randomUUID()
  reply('/cli-grants', [{ authorizationId: device, name: '合成 CLI', authorizedAt: at(-60000), grant: null }])
  reply('/challenges', { challengeId, expiresAt: at(60000) })
  await unlock()
  await click('Agent 与 CLI')
  expect(document.body.textContent).toContain('合成 CLI')
  const select = document.querySelector('select')!
  select.value = '10080'
  select.dispatchEvent(new Event('change'))
  await flush()
  await click('授权')
  expect(calls.at(-1)?.body).toEqual({ action: 'cli_grant', device, durationMinutes: 10080 })
  expect(document.body.textContent).toContain('7 天')
  handlers.set('/cli-grants', () => calls.at(-1)?.method === 'POST' ? new Response(null, { status: 204 })
    : Response.json([{ authorizationId: device, name: '合成 CLI', authorizedAt: at(-60000),
      grant: { id: grantId, createdAt: at(0), expiresAt: at(604800000), lastUsedAt: null } }]))
  fill('input[type=password]', phrase)
  await click('确认授权')
  const write = calls.find(c => c.path === '/cli-grants' && c.method === 'POST')!
  expect(write.body).toEqual({ device, durationMinutes: 10080, challengeId, passphrase: phrase })
  expect(document.body.textContent).toContain('已授权')
  expect(document.querySelector('input[type=password]')).toBeNull()
  handlers.set('/cli-grants/' + grantId, () => new Response(null, { status: 204 }))
  reply('/cli-grants', [{ authorizationId: device, name: '合成 CLI', authorizedAt: at(-60000), grant: null }])
  await click('撤销')
  expect(calls.some(c => c.path === '/cli-grants/' + grantId && c.method === 'DELETE')).toBe(true)
  expect(document.body.textContent).toContain('未授权')
  expect(calls.some(c => c.path.includes('field-actions'))).toBe(false)
})
it('rechecks uncertain stop, then requires a separate explicit challenge to return to Legacy', async () => {
  await unlock()
  reply(consumer, { ...disabled, source: 'Legacy' })
  await click('后台摘要')
  await click('撤销并停用')
  expect(calls.some(c => c.path === '/consumers/stop')).toBe(false)
  handlers.set('/consumers/stop', () => { throw new TypeError('lost') })
  reply(consumer, disabled)
  await click('确认停用后台')
  expect(calls.filter(c => c.path === '/consumers/stop')).toHaveLength(1)
  expect(calls.at(-1)?.path).toBe(consumer)
  expect(document.body.textContent).toContain('已停用')
  reply('/challenges', { challengeId, expiresAt: at(60000) })
  await click('切回主机原有配置（Legacy）')
  const intent = { action: 'source', source: 'Legacy', generation: 4 }
  expect(calls.at(-1)?.body).toEqual(intent)
  expect(document.body.textContent).toContain('常规索引')
  handlers.set(consumer + '/source', () => new Response(null, { status: 204 }))
  fill('input[type=password]', phrase)
  await click('确认切回 Legacy')
  expect(calls.at(-2)?.body).toEqual({ ...intent, challengeId, passphrase: phrase })
})
it('keeps recovery warnings after locking and prevents reactivating an isolated deployment', async () => {
  reply('/status', { state: 'enabled', unlocked: false, recoveryIsolated: true })
  reply(consumer, disabled)
  await unlock()
  await click('后台摘要')
  expect(document.body.textContent).toContain('恢复隔离中')
  expect(document.body.textContent).not.toContain('切回主机原有配置')
  await click('锁定此标签页')
  expect(document.body.textContent).toContain('站点短链')
})

it('destroys editor fields and a rejected clipboard buffer when switching views', async () => {
  clip.mockRejectedValue(new Error('denied'))
  await detail()
  await click('复制')
  expect(document.body.textContent).toContain('再次点击以复制')
  await click('编辑')
  await click('替换')
  fill('input[type=password]', value)
  panel.value = ''
  await flush()
  expect(document.querySelector('input')).toBeNull()
  reply('/status', { state: 'enabled', unlocked: true, ...lease() })
  panel.value = 'settings'
  await flush()
  document.querySelector<HTMLButtonElement>('.vault-entry')!.click()
  await flush()
  expect(document.body.textContent).not.toContain('再次点击以复制')
  expect(clip).toHaveBeenCalledTimes(1)
  await click('编辑')
  await click('替换')
  expect(document.querySelector<HTMLInputElement>('input[type=password]')?.value).toBe('')
})

it('preserves stop confirmation while checking the resumed session and stops exactly once', async () => {
  reply('/status', { state: 'enabled', unlocked: false, recoveryIsolated: false })
  await unlock()
  reply(consumer, { ...disabled, source: 'VaultManaged' })
  await click('后台摘要')
  await click('撤销并停用')
  let resolve!: (response: Response) => void
  handlers.set('/status', () => new Promise<Response>(done => { resolve = done }))
  document.dispatchEvent(new Event('visibilitychange'))
  await flush()
  const stop = button('确认停用后台')
  expect(stop.disabled).toBe(true)
  stop.dispatchEvent(new MouseEvent('click'))
  await flush()
  expect(button('确认停用后台')).toBe(stop)
  expect(calls.some(c => c.path === '/consumers/stop')).toBe(false)
  resolve(Response.json({ ...lease(), state: 'enabled', unlocked: true, recoveryIsolated: false }))
  await flush()
  handlers.set('/consumers/stop', () => new Response(null, { status: 204 }))
  reply(consumer, disabled)
  await click('确认停用后台')
  expect(calls.filter(c => c.path === '/consumers/stop')).toHaveLength(1)
  expect(document.body.textContent).toContain('来源 · 已停用')
})

async function createDraft() {
  await unlock()
  await click('新建条目')
  fill('[data-input=title]', item.title)
  fill('input[type=password]', value)
}
it.each([502, 504, 'offline'])('reconciles uncertain creation after %s without resubmitting or keeping a draft', async failure => {
  await createDraft()
  handlers.set('/items', () => {
    if (failure === 'offline') {
      window.dispatchEvent(new Event('offline'))
      throw new TypeError('offline')
    }
    return new Response('gateway', { status: Number(failure) })
  })
  await click('保存')
  expect(document.querySelector('input')).toBeNull()
  expect(document.querySelector('[role=alert]')?.textContent).not.toContain('钥槽')
  const key = calls.find(c => c.path === '/items')!.headers.get('Idempotency-Key')
  reply('/receipts/' + key, { action: 'create', itemId: id })
  await click('重新连接')
  fill('input[type=password]', phrase)
  await click('解锁')
  expect(calls.slice(-2).map(c => c.path)).toEqual(['/receipts/' + key, '/items/search'])
  expect(document.body.textContent).toContain('上次操作已完成')
  expect(calls.filter(c => c.path === '/items')).toHaveLength(1)
})
it('does not reconcile an explicitly rejected creation', async () => {
  await createDraft()
  reply('/items', { code: 'invalid_request' }, 400)
  await click('保存')
  expect(document.body.textContent).toContain('操作未完成')
  await click('锁定此标签页')
  fill('input[type=password]', phrase)
  await click('解锁')
  expect(calls.some(c => c.path.startsWith('/receipts/'))).toBe(false)
})
it('finds an edited folder using either pasted or trimmed input', async () => {
  await detail()
  await click('编辑')
  await click('组织')
  const pasted = '　工作 项目  '
  fill('[data-input=folder]', pasted)
  reply(endpoint, { itemId: id })
  await click('保存')
  const folder = calls.find(c => c.method === 'PATCH')!.body.folder
  handlers.set('/items/search', () => {
    const items = calls.at(-1)!.body.folder === folder ? [{ ...item, folder }] : []
    return Response.json({ items, total: items.length })
  })
  for (const query of [pasted, '工作 项目']) {
    fill('input[aria-label=目录]', query)
    await click('查找')
    expect(calls.at(-1)?.body.folder).toBe('工作 项目')
    expect(document.querySelector('.vault-entry')?.textContent).toContain(item.title)
  }
})
it('clears an existing folder with whitespace alone', async () => {
  await detail()
  await click('编辑')
  await click('组织')
  fill('[data-input=folder]', ' 　 ')
  reply(endpoint, { itemId: id })
  await click('保存')
  expect(calls.find(c => c.method === 'PATCH')?.body.folder).toBe('')
})
it('counts Unicode code points after trimming the folder and focuses its tab on overflow', async () => {
  await createDraft()
  const folder = '🗂'.repeat(120)
  await click('组织')
  fill('[data-input=folder]', ' ' + folder + '项 ')
  await click('内容')
  await click('保存')
  expect(document.activeElement?.getAttribute('data-input')).toBe('folder')
  expect(document.body.textContent).toContain('目录最多 120 个字符')
  expect(calls.some(c => c.path === '/items')).toBe(false)
  fill('[data-input=folder]', ' ' + folder + ' ')
  reply('/items', { itemId: id })
  await click('保存')
  expect(calls.find(c => c.path === '/items')?.body.folder).toBe(folder)
})
it('discards stale setup after another tab enables the vault', async () => {
  reply('/status', { state: 'awaiting_setup', unlocked: false })
  const intentId = crypto.randomUUID()
  reply('/setup-intents', { intentId, expiresAt: at(600000) })
  reply('/enable', { code: 'state_conflict' }, 409)
  mount()
  await flush()
  await click('申请操作编号')
  for (const input of document.querySelectorAll('input')) {
    input.value = phrase
    input.dispatchEvent(new Event('input'))
  }
  await click('启用机密库')
  reply('/status', { state: 'enabled', unlocked: false })
  await click('重新检查状态')
  expect(document.body.textContent).not.toContain('一次性启用码')
  expect(document.querySelectorAll('input')).toHaveLength(1)
  fill('input[type=password]', phrase)
  await click('解锁')
  expect(calls.filter(c => c.path === '/enable')).toHaveLength(1)
  expect(calls.at(-2)?.path).toBe('/unlock')
})
it.each([true, false])('positions the recovery notice only on isolated entry (%s)', async recoveryIsolated => {
  reply('/status', { state: 'enabled', unlocked: false, recoveryIsolated })
  mount()
  await flush()
  const scroller = document.querySelector<HTMLElement>('.vault')!.parentElement!
  scroller.classList.add('settings-content')
  scroller.scrollTop = 80
  fill('input[type=password]', phrase)
  await click('解锁')
  expect(scroller.scrollTop).toBe(recoveryIsolated ? 0 : 80)
  expect(document.activeElement).toBe(document.querySelector(recoveryIsolated ? 'aside' : '.vault-stack'))
  scroller.scrollTop = 60
  await click('查找')
  expect(scroller.scrollTop).toBe(60)
})
