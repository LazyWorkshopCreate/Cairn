// @vitest-environment happy-dom
import { MessageChannel as NodeMessageChannel } from 'node:worker_threads'
import { createApp, type App as VueApp } from 'vue'
import { createMemoryHistory, createRouter } from 'vue-router'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import App from '../App.vue'
import { router as appRouter } from '../router'
import { flushEditorBuffers, storeDesktopEdit } from './editorRecovery'
import { desktopMediaUrl } from './assets'
import type { DesktopAccessStatus, PairingPreview } from './session'

type CloseEvent = { defaultPrevented: boolean; preventDefault(): void }

const mock = vi.hoisted(() => ({
  invoke: vi.fn(),
  events: new Map<string, (event: { payload: unknown }) => void>(),
  closeListener: undefined as undefined | ((event: CloseEvent) => Promise<void>),
  destroy: vi.fn(async () => {}),
}))

vi.mock('@tauri-apps/api/core', () => ({ invoke: mock.invoke }))
vi.mock('@tauri-apps/api/event', () => ({
  listen: async (name: string, handler: (event: { payload: unknown }) => void) => {
    mock.events.set(name, handler)
    return () => mock.events.delete(name)
  },
}))
vi.mock('@tauri-apps/api/window', () => ({
  getCurrentWindow: () => ({
    onCloseRequested: async (listener: (event: CloseEvent) => Promise<void>) => {
      mock.closeListener = listener
      return () => { mock.closeListener = undefined }
    },
  }),
}))
vi.mock('./updates', () => ({ startDesktopUpdateMonitor: () => () => {}, desktopUpdateState: { status: 'idle' } }))
vi.mock('../dialog', () => ({ confirmAction: async () => true, promptName: async () => null }))
vi.mock('../SourceEditor.vue', () => ({
  default: {
    props: ['modelValue'], emits: ['update:modelValue'],
    template: `<textarea class="test-editor" :value="modelValue" @input="$emit('update:modelValue', $event.target.value)"/>`,
  },
}))
vi.mock('element-plus', async () => {
  const { defineComponent, h, onMounted, ref } = await import('vue')
  return {
  ElDialog: defineComponent({
    props: ['modelValue'],
    setup(props, { slots }) {
      return () => props.modelValue ? h('div', { role: 'dialog' }, [slots.default?.(), slots.footer?.()]) : null
    },
  }),
  ElTree: defineComponent({
    props: ['load'], emits: ['node-click'],
    setup(props, { emit }) {
      const nodes = ref<{ id: string; name: string }[]>([])
      onMounted(() => props.load({ level: 0 }, (items: typeof nodes.value) => { nodes.value = items }))
      return () => h('div', nodes.value.map(node => h('button', { onClick: () => emit('node-click', node) }, node.name)))
    },
  }),
  }
})

const ws = '00000000-0000-4000-8000-000000000001'
const extra = '00000000-0000-4000-8000-000000000002'
const localRevision = '00000000-0000-4000-8000-000000000003'
const serverRevision = '00000000-0000-4000-8000-000000000004'
const serverTag = `"${serverRevision.replaceAll('-', '')}"`
const nodes = [
  { id: '00000000-0000-4000-8000-000000000005', name: 'draft.md', kind: 1 },
  { id: '00000000-0000-4000-8000-000000000006', name: 'cached.png', kind: 3 },
  { id: '00000000-0000-4000-8000-000000000007', name: 'cached.pdf', kind: 4 },
  { id: '00000000-0000-4000-8000-000000000008', name: 'sample.mp3', kind: 4 },
].map(node => ({ ...node, path: node.name, parentId: 'root', treeVersion: 1, tags: [], hasChildren: false }))
const pdf = '%PDF-1.4 example'
const encode = (value: string) => [...new TextEncoder().encode(value)]
const apps: VueApp[] = []
let access: DesktopAccessStatus
let pending: number
let buffer: { content: string } | null
let failSave: boolean
let remoteEdit: boolean
let replacement: PairingPreview | null
let persistBuffer: (value: typeof buffer) => Promise<void>
const conflictId = '00000000-0000-4000-8000-000000000019'
const replacementNode = { ...nodes[0], id: '00000000-0000-4000-8000-000000000020' }
const movedNode = { ...nodes[0], name: 'Moved.md', path: 'Moved.md', treeVersion: 2 }
const replacementTag = '"replacement-b"'
const acceptedTag = '"accepted-l2"'
const L1 = 'First offline edit L1'
const L2 = 'Second unsaved edit L2'
const L3 = 'Next offline edit L3'
const remoteVersion = 'Server version of moved document A'
const replacementVersion = 'Replacement document B'

class SaveConflictScenario {
  remoteMoved = false
  cacheMoved = false
  conflict = false
  identityError: 'missing' | 'mismatch' | 'deleted' | null = null
  remoteContent = remoteVersion
  remoteTag = serverTag
  cachedContent = 'Base'
  cachedTag = '"base"'
  pendingDraft: string | null = null

  resolve(args: Record<string, any>) {
    expect(args.target).toEqual({ workspaceId: ws, nodeId: nodes[0].id,
      conflictId, path: movedNode.path, etag: this.remoteTag })
    expect(args.draft).toBe(L2)
    expect(this.conflict).toBe(true)
    if (args.overwrite) {
      this.remoteContent = args.draft
      this.remoteTag = acceptedTag
    }
    this.cachedContent = this.remoteContent
    this.cachedTag = this.remoteTag
    this.cacheMoved = true
    this.conflict = false
    this.pendingDraft = null
    pending = 0
    return response(this.cachedContent, { etag: this.cachedTag, 'x-cairn-node-id': nodes[0].id })
  }

  replay() {
    expect(this.conflict).toBe(false)
    expect(this.pendingDraft).toBe(L3)
    this.remoteContent = this.cachedContent = this.pendingDraft!
    this.remoteTag = this.cachedTag = '"replayed-l3"'
    this.pendingDraft = null
    pending = 0
    return { succeeded: 1, conflicts: 0 }
  }

  request(path: string, args: Record<string, any>) {
    const online = access === 'online'
    if (path.includes('/files/tree')) {
      const moved = this.cacheMoved || (online && this.remoteMoved)
      return response(JSON.stringify({ parentId: 'root', nodes: moved
        ? [movedNode, replacementNode, ...nodes.slice(1)] : nodes }))
    }
    if (path.endsWith(`/nodes/${nodes[0].id}`)) {
      if (this.identityError === 'deleted') return response('{}', {}, 404)
      return response(JSON.stringify(this.cacheMoved || (this.remoteMoved && online) ? movedNode : nodes[0]))
    }
    const oldPath = path.endsWith('/draft.md')
    if (!oldPath && !path.endsWith('/Moved.md')) return
    if (args.method === 'PUT') {
      if (online && this.pendingDraft === L1) {
        this.conflict = true
        return response('{}', { 'x-cairn-conflict-id': conflictId, etag: this.remoteTag }, 412)
      }
      expect(online).toBe(false)
      expect(args.headers['If-Match']).toBe(this.cachedTag)
      this.pendingDraft = new TextDecoder().decode(new Uint8Array(args.body))
      this.cachedTag = `"${localRevision}"`
      pending = 1
      return { ...response('', { etag: this.cachedTag }), responseSource: 'queuedLocalWrite' }
    }
    if (oldPath && (this.cacheMoved || (online && this.remoteMoved && args.networkOnly))) {
      return response(replacementVersion, { 'x-cairn-node-id': replacementNode.id, etag: replacementTag })
    }
    if (args.networkOnly && this.remoteMoved) {
      const identity = this.identityError === 'mismatch' ? replacementNode.id : nodes[0].id
      return response(this.remoteContent, { etag: this.remoteTag,
        ...(this.identityError === 'missing' ? {} : { 'x-cairn-node-id': identity }) })
    }
    return response(this.pendingDraft ?? this.cachedContent, {
      'x-cairn-node-id': nodes[0].id, etag: this.cachedTag,
    })
  }
}
let recovery: SaveConflictScenario | undefined

function response(value: string, headers: Record<string, string> = {}, status = 200) {
  return { status, headers, body: encode(value), responseSource: access === 'online' ? 'network' : 'offlineFallback' }
}

beforeEach(() => {
  Object.assign(window, { __CAIRN_DESKTOP__: true, __TAURI_INTERNALS__: {} })
  access = 'network_offline'
  pending = 0
  buffer = null
  failSave = false
  remoteEdit = false
  recovery = undefined
  replacement = null
  persistBuffer = async value => { buffer = value }
  mock.events.clear()
  mock.destroy.mockClear()
  mock.invoke.mockReset()
  mock.invoke.mockImplementation(async (command: string, args: Record<string, any> = {}) => {
    if (command === 'session_status') return { signedIn: access !== 'unpaired', instanceId: 'instance' }
    if (command === 'session_access_status') return access
    if (command === 'pending_pairing') return replacement
    if (command === 'cancel_pairing') {
      expect(args.id).toBe(replacement?.id)
      replacement = null
      return
    }
    if (command === 'session_logout') {
      expect(args.confirmedVersion).toBe(1)
      access = 'unpaired'
      pending = 0
      buffer = null
      return
    }
    if (command === 'confirm_pairing') {
      expect(access).toBe('unpaired')
      expect(args.id).toBe(replacement?.id)
      replacement = null
      access = 'online'
      return { signedIn: true }
    }
    if (command === 'sync_status' || command === 'list_conflicts') return []
    if (command === 'read_editor_buffer') return buffer
    if (command === 'store_editor_buffer') return persistBuffer(args.buffer)
    if (command === 'unsynced_summary') return {
      pendingOps: pending, conflicts: 0, editorBuffers: buffer ? 1 : 0, summaryVersion: 1,
      hasUnsynced: !!buffer || pending > 0, workspaces: [],
    }
    if (command === 'export_all_unsynced_drafts') return Number(!!buffer) + pending
    if (command === 'resolve_save_conflict' && recovery) return recovery.resolve(args)
    if (command === 'sync_now') {
      if (recovery) return recovery.replay()
      throw new Error('同步不可用')
    }
    if (command !== 'api_request') return []
    const path: string = args.path
    if (path === '/v1/workspaces') {
      const workspaces = [{ id: ws, name: '缓存空间' }]
      if (access === 'online') workspaces.push({ id: extra, name: '在线空间' })
      return response(JSON.stringify({ defaultWorkspaceId: ws,
        workspaces: workspaces.map(item => ({ ...item, ownerUserId: 'owner', role: 4, tags: [] })) }))
    }
    const recoveryResponse = recovery?.request(path, args)
    if (recoveryResponse) return recoveryResponse
    if (path.includes('/files/tree')) return response(JSON.stringify({ parentId: 'root', nodes }))
    const node = nodes.find(node => path.includes(node.name) || path.endsWith(`/${node.id}`) || path.includes(`/${node.id}/content`))
    if (args.method === 'PUT') {
      if (failSave) {
        access = 'device_revoked'
        mock.events.get('desktop:access')?.({ payload: access })
        throw new Error('设备授权已撤销')
      }
      if (remoteEdit) return response('{}', {}, 412)
      const result = response('', { etag: access === 'online' ? serverTag : `"${localRevision}"` })
      return access === 'online' ? result : { ...result, responseSource: 'queuedLocalWrite' }
    }
    if (path.includes('/index')) return response('{"tags":[]}')
    if (path.includes('/revisions')) return response('{"items":[],"currentRevisionNumber":null}')
    if (node && path.endsWith(`/nodes/${node.id}`)) return response(JSON.stringify(node))
    if (node) {
      const mime = node.kind === 4 ? 'application/pdf' : node.kind === 3 ? 'image/png' : 'text/plain'
      const text = remoteEdit ? (args.networkOnly ? 'Remote server edit' : 'Pending local copy') : 'Base'
      return response(args.method === 'HEAD' ? '' : node.kind === 4 ? pdf : node.kind === 3 ? 'PNG' : text, {
        'x-cairn-node-id': node.id, 'content-type': mime, etag: '"base"',
      })
    }
    return response('[]')
  })
})

afterEach(async () => {
  await flushEditorBuffers()
  vi.restoreAllMocks()
  vi.unstubAllGlobals()
  apps.splice(0).forEach(app => app.unmount())
  document.body.textContent = ''
  Object.assign(window, { __CAIRN_DESKTOP__: false, __TAURI_INTERNALS__: undefined })
})

async function mount(file = 'draft.md') {
  const router = createRouter({ history: createMemoryHistory(), routes: appRouter.options.routes })
  await router.push(`/knowledge/${ws}`)
  const host = document.createElement('div')
  document.body.appendChild(host)
  const app = createApp(App)
  app.use(router).mount(host)
  apps.push(app)
  await vi.waitFor(() => expect(button(host, file)).toBeDefined(), { timeout: 5000 })
  return { host, router, unmount: () => { apps.splice(apps.indexOf(app), 1); app.unmount(); host.remove() } }
}

function button(host: HTMLElement, text: string) {
  return [...host.querySelectorAll('button')].find(item => item.textContent?.trim() === text)
}

async function enter(host: HTMLElement, text: string) {
  const editor = await vi.waitFor(() => {
    const element = host.querySelector<HTMLTextAreaElement>('.test-editor')
    expect(element).toBeTruthy()
    return element!
  })
  editor.value = text
  editor.dispatchEvent(new Event('input'))
  await vi.waitFor(() => expect(buffer?.content).toBe(text))
}

async function openDraft(host: HTMLElement, file = 'draft.md') {
  button(host, file)!.click()
  await vi.waitFor(() => expect(button(host, '源码')).toBeDefined())
  button(host, '源码')!.click()
}

function save(host: HTMLElement) {
  const target = [...host.querySelectorAll<HTMLButtonElement>('button[aria-label="保存"]')].find(item => !item.disabled)
  expect(target).toBeDefined()
  target!.click()
}

function emitAccess(status: DesktopAccessStatus) {
  access = status
  mock.events.get('desktop:access')?.({ payload: status })
}

async function requestClose() {
  const event: CloseEvent = {
    defaultPrevented: false,
    preventDefault() { this.defaultPrevented = true },
  }
  await mock.closeListener!(event)
  if (!event.defaultPrevented) await mock.destroy()
  return event.defaultPrevented
}

function writeClosingDraft() {
  return storeDesktopEdit({
    instanceId: 'instance', workspaceId: ws, nodeId: nodes[0].id,
    buffer: { filePath: 'draft.md', etag: '"base"', content: 'Draft at window close' },
  })
}

describe('desktop workbench recovery', () => {
  it('lets Tauri destroy a clean window on the first close request', async () => {
    await mount()
    expect(await requestClose()).toBe(false)
    expect(mock.destroy).toHaveBeenCalledOnce()
    expect(mock.invoke.mock.calls.some(([command]) => command === 'store_editor_buffer')).toBe(false)
  })

  it('waits for the pending dirty buffer before destroying and prevents overlapping closes', async () => {
    await mount()
    let finishWrite!: () => void
    const stored = new Promise<void>(resolve => { finishWrite = resolve })
    persistBuffer = async value => { await stored; buffer = value }
    const writing = writeClosingDraft()
    const closing = requestClose()
    expect(await requestClose()).toBe(true)
    expect(mock.destroy).not.toHaveBeenCalled()
    finishWrite()
    await writing
    expect(await closing).toBe(false)
    expect(buffer?.content).toBe('Draft at window close')
    expect(mock.destroy).toHaveBeenCalledOnce()
  })

  it('keeps the window open on flush failure and destroys it after a successful retry', async () => {
    const { host } = await mount()
    persistBuffer = async () => { throw new Error('离线草稿写入失败') }
    const writing = writeClosingDraft()
    const closing = requestClose()
    await expect(writing).rejects.toThrow('离线草稿写入失败')
    expect(await closing).toBe(true)
    expect(mock.destroy).not.toHaveBeenCalled()
    await vi.waitFor(() => expect(host.querySelector('.form-error[role="alert"]')?.textContent).toContain('离线草稿写入失败'))
    persistBuffer = async value => { buffer = value }
    expect(await requestClose()).toBe(false)
    expect(buffer?.content).toBe('Draft at window close')
    expect(mock.destroy).toHaveBeenCalledOnce()
  })

  it.each(['online', 'device_revoked'] as const)('handles a replacement link while %s through the draft guard', async initial => {
    access = 'online'
    const { host } = await mount()
    await openDraft(host)
    await enter(host, 'Save or discard before disconnecting')
    emitAccess(initial)
    replacement = { id: 'replacement', server: 'https://personal.example/', privateHttp: false, fingerprint: null }
    mock.events.get('desktop:pairing')?.({ payload: replacement })
    await vi.waitFor(() => expect(button(host, '确认配对')?.disabled).toBe(true))
    if (initial === 'online') {
      button(host, '退出')!.click()
    } else {
      vi.spyOn(window, 'confirm').mockReturnValue(true)
      button(host, '断开授权')!.click()
    }
    await vi.waitFor(() => expect(host.textContent).toContain('份未保存编辑'))
    const discard = await vi.waitFor(() => {
      const target = [...host.querySelectorAll('button')].find(item => item.textContent?.startsWith('放弃未同步内容并'))
      expect(target).toBeDefined()
      return target!
    })
    expect(mock.invoke.mock.calls.some(([command]) => command === 'session_logout')).toBe(false)
    discard.click()
    await vi.waitFor(() => expect(button(host, '确认配对')?.disabled).toBe(false))
    expect(mock.invoke).toHaveBeenCalledWith('session_logout', { confirmedVersion: 1 })
    expect(mock.invoke.mock.calls.filter(([command]) => command === 'pending_pairing')).toHaveLength(2)
    button(host, '确认配对')!.click()
    await vi.waitFor(() => expect(button(host, 'draft.md')).toBeDefined())
    expect(button(host, '确认配对')).toBeUndefined()
    expect(replacement).toBeNull()
  })

  it('clears the replacement preview and pending IPC state on explicit cancellation', async () => {
    const { host } = await mount()
    replacement = { id: 'cancelled', server: 'https://personal.example/', privateHttp: false, fingerprint: null }
    mock.events.get('desktop:pairing')?.({ payload: replacement })
    await vi.waitFor(() => expect(button(host, '确认配对')).toBeDefined())
    button(host, '取消')!.click()
    await vi.waitFor(() => expect(button(host, '确认配对')).toBeUndefined())
    expect(mock.invoke).toHaveBeenCalledWith('cancel_pairing', { id: 'cancelled' })
    expect(replacement).toBeNull()
  })

  it('opens cached image and PDF from the tree and transfers offline PDF bytes over MessageChannel', async () => {
    const { host } = await mount()
    button(host, 'cached.png')!.click()
    await vi.waitFor(() => {
      expect(mock.invoke).toHaveBeenCalledWith('api_request', expect.objectContaining({ method: 'HEAD', path: expect.stringContaining('/cached.png') }))
      expect(mock.invoke).toHaveBeenCalledWith('api_request', expect.objectContaining({ method: 'GET', path: expect.stringContaining('/cached.png') }))
    })
    button(host, 'cached.pdf')!.click()
    await vi.waitFor(() => expect(button(host, '打开 PDF 查看器 ↗')).toBeDefined())
    vi.stubGlobal('MessageChannel', NodeMessageChannel)
    let received: string | undefined
    let connected = false
    const peer = { postMessage(init: unknown, _origin: string, ports: MessagePort[]) {
      expect(init).toMatchObject({ type: 'kb:init', version: 1 })
      connected = true
      const [port] = ports
      port.onmessage = ({ data }) => {
        expect(data.type).toBe('kb:document')
        received = new TextDecoder().decode(data.data)
        port.postMessage({ type: 'kb:rendered', page: 1, pages: 1 })
        port.close()
      }
      port.postMessage({ type: 'kb:ready' })
    } }
    const contentWindow = Object.getOwnPropertyDescriptor(window.HTMLIFrameElement.prototype, 'contentWindow')!.get!
    vi.spyOn(window.HTMLIFrameElement.prototype, 'contentWindow', 'get').mockImplementation(function (this: HTMLIFrameElement) {
      return this.title === 'PDF 查看器' ? peer as unknown as Window : contentWindow.call(this)
    })
    button(host, '打开 PDF 查看器 ↗')!.click()
    const iframe = await vi.waitFor(() => {
      const viewer = host.querySelector<HTMLIFrameElement>('iframe[title="PDF 查看器"]')
      expect(viewer).toBeTruthy()
      return viewer!
    })
    if (!connected) iframe.dispatchEvent(new Event('load'))
    await vi.waitFor(() => expect(received).toBe(pdf))
    await vi.waitFor(() => expect(host.textContent).toContain('第 1 / 1 页'))
    const requests = mock.invoke.mock.calls.filter(([command]) => command === 'api_request').map(([, args]) => args)
    const head = requests.findIndex(args => args.method === 'HEAD' && args.path.endsWith('/cached.pdf'))
    const get = requests.findIndex(args => args.method === 'GET' && args.path.endsWith(`/${nodes[2].id}/content`))
    expect(head).toBeGreaterThanOrEqual(0)
    expect(get).toBeGreaterThan(head)
  }, 10_000)

  it('uses the local authenticated media route and saves cached PDF bytes via IPC', async () => {
    const { host } = await mount()
    button(host, 'sample.mp3')!.click()
    await vi.waitFor(() => expect(host.querySelector('audio')?.getAttribute('src')).toBe(
      desktopMediaUrl(ws, nodes[3].id, '"base"', false),
    ))
    expect(host.querySelector('audio')?.getAttribute('src')).toContain(`/media/${ws}/current/${nodes[3].id}`)
    button(host, 'cached.pdf')!.click()
    await vi.waitFor(() => expect(button(host, '打开 PDF 查看器 ↗')).toBeDefined())
    button(host, '下载原文件')!.click()
    await vi.waitFor(() => expect(mock.invoke).toHaveBeenCalledWith('save_export',
      new Uint8Array(encode(pdf)), { headers: { 'x-cairn-export-name': 'cached.pdf' } }))
  })

  it('keeps the browser media URL and native download anchor', async () => {
    Object.assign(window, { __CAIRN_DESKTOP__: false })
    access = 'online'
    vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const href = input instanceof Request ? input.url : String(input)
      const url = new URL(href, location.origin)
      if (url.pathname === '/v1/auth/config') return Response.json({ paired: true })
      const result = await mock.invoke('api_request', { method: init?.method ?? 'GET', path: url.pathname + url.search })
      return new Response(result.body.length ? new Uint8Array(result.body) : null,
        { status: result.status, headers: result.headers })
    }))
    const { host } = await mount()
    button(host, 'sample.mp3')!.click()
    await vi.waitFor(() => {
      expect(host.querySelector('audio')?.getAttribute('src')).toMatch(/^\/v1\//)
      const anchor = host.querySelector<HTMLAnchorElement>('a[download="sample.mp3"]')
      expect(anchor?.getAttribute('href')).toMatch(/^\/v1\//)
    })
    expect(mock.invoke.mock.calls.some(([command]) => command === 'save_export')).toBe(false)
  })

  it('exposes offline draft export if revocation arrives while the owner is typing', async () => {
    const { host } = await mount()
    await openDraft(host)
    await enter(host, 'Typing as the device is revoked')
    emitAccess('device_revoked')
    await vi.waitFor(() => expect(button(host, '导出草稿')).toBeDefined())
    expect(host.textContent).toContain('未保存编辑 1 份')
  })

  it.each([0, 1])('retains the current editor buffer after rejected Save with %i older operations', async older => {
    pending = older
    const { host } = await mount()
    await openDraft(host)
    await enter(host, 'Latest text still in the editor')
    failSave = true
    save(host)
    await vi.waitFor(() => expect(host.textContent).toContain('未保存编辑 1 份'))
    button(host, '导出草稿')!.click()
    await vi.waitFor(() => expect(host.textContent).toContain(`已导出 ${older + 1} 份草稿`))
    expect(buffer?.content).toBe('Latest text still in the editor')
  })

  it.each(['device_revoked', 'network_offline'] as const)('reconciles access after manual Sync rejects (%s)', async next => {
    access = 'online'
    const { host } = await mount()
    await openDraft(host)
    await enter(host, 'Draft before manual sync')
    access = next
    const status = host.querySelector<HTMLButtonElement>('.desktop-sync-status')!
    status.click()
    const sync = await vi.waitFor(() => {
      const candidate = button(host, '立即同步')
      expect(candidate).toBeDefined()
      return candidate!
    })
    sync.click()
    await vi.waitFor(() => expect(button(host, '导出草稿')).toBeDefined())
    expect(mock.invoke).toHaveBeenCalledWith('sync_now', { workspaceId: ws })
    expect(host.textContent).toContain(next === 'device_revoked' ? '设备授权已撤销' : '当前离线')
  })

  it('loads the online catalog without replacing the mounted dirty editor', async () => {
    const { host } = await mount()
    await openDraft(host)
    await enter(host, 'Keep this text')
    emitAccess('online')
    host.querySelector<HTMLButtonElement>('.workspace-switch-button')!.click()
    await vi.waitFor(() => {
      expect(mock.invoke).toHaveBeenCalledWith('api_request', expect.objectContaining({ path: '/v1/workspaces', networkOnly: true }))
      expect(host.textContent).toContain('在线空间')
    })
    expect(host.querySelector<HTMLTextAreaElement>('.test-editor')?.value).toBe('Keep this text')
  })

  it.each([false, true])('uses the acknowledged tag on the next Save and preserves a genuine conflict (%s)', async hasRemoteEdit => {
    const { host } = await mount()
    await openDraft(host)
    await enter(host, 'Offline edit')
    save(host)
    await vi.waitFor(() => expect(buffer).toBeNull())
    await enter(host, 'More typing')
    emitAccess('online')
    mock.events.get('desktop:revision-synced')?.({ payload: {
      workspaceId: ws, nodeId: nodes[0].id, localRevisionId: localRevision, serverRevisionId: serverRevision, serverEtag: serverTag,
    } })
    expect(host.querySelector<HTMLTextAreaElement>('.test-editor')?.value).toBe('More typing')
    remoteEdit = hasRemoteEdit
    save(host)
    await vi.waitFor(() => expect(mock.invoke).toHaveBeenCalledWith('api_request', expect.objectContaining({
      method: 'PUT', headers: expect.objectContaining({ 'If-Match': serverTag }),
    })))
    if (hasRemoteEdit) await vi.waitFor(() => {
      expect(host.textContent).toContain('保存冲突')
      expect(mock.invoke).toHaveBeenCalledWith('api_request',
        expect.objectContaining({ method: 'GET', path: expect.stringContaining('/draft.md'), networkOnly: true }))
      expect(host.textContent).toContain('Remote server edit')
      expect(host.textContent).not.toContain('Pending local copy')
    })
    else await vi.waitFor(() => expect(buffer).toBeNull())
  })

  it.each([false, true])('resolves a save-first moved-node conflict and replays the next offline Save (overwrite=%s)', async overwrite => {
    const scenario = recovery = new SaveConflictScenario()
    const mounted = await mount()
    const { host, router } = mounted
    await openDraft(host)
    await enter(host, L1)
    save(host)
    await vi.waitFor(() => expect(buffer).toBeNull())
    await enter(host, L2)

    scenario.remoteMoved = true
    emitAccess('online')
    save(host)
    const choice = overwrite ? '保留我的修改并覆盖保存' : '使用服务器最新版本覆盖本地'
    await vi.waitFor(() => {
      expect(button(host, choice)?.disabled).toBe(false)
      expect(host.textContent).toContain(remoteVersion)
      expect(host.textContent).not.toContain(replacementVersion)
      expect(host.textContent).toContain(L2)
    })
    const calls = mock.invoke.mock.calls.filter(([command]) => command === 'api_request')
    expect(calls).toContainEqual(['api_request', expect.objectContaining({
      method: 'GET', path: `/v1/workspaces/${ws}/files/nodes/${nodes[0].id}`, networkOnly: true,
    })])
    expect(calls).toContainEqual(['api_request', expect.objectContaining({
      method: 'GET', path: `/v1/workspaces/${ws}/files/Moved.md`, networkOnly: true,
    })])
    expect(calls).not.toContainEqual(['api_request', expect.objectContaining({
      path: `/v1/workspaces/${ws}/files/draft.md`, networkOnly: true,
    })])
    button(host, choice)!.click()
    const expected = overwrite ? L2 : remoteVersion
    await vi.waitFor(() => {
      expect(buffer).toBeNull()
      expect(scenario.conflict).toBe(false)
      expect(router.currentRoute.value.query.path).toBe('Moved.md')
      expect(host.querySelector<HTMLTextAreaElement>('.test-editor')?.value).toBe(expected)
    })

    button(host, 'draft.md')!.click()
    await vi.waitFor(() => expect(router.currentRoute.value.params.fileId).toBe(replacementNode.id))
    button(host, '源码')!.click()
    await vi.waitFor(() => expect(host.querySelector<HTMLTextAreaElement>('.test-editor')?.value).toBe(replacementVersion))
    button(host, 'Moved.md')!.click()
    await vi.waitFor(() => expect(router.currentRoute.value.params.fileId).toBe(nodes[0].id))
    button(host, '源码')!.click()
    await vi.waitFor(() => expect(host.querySelector<HTMLTextAreaElement>('.test-editor')?.value).toBe(expected))
    mounted.unmount()

    access = 'network_offline'
    const restarted = await mount('Moved.md')
    await openDraft(restarted.host, 'Moved.md')
    await vi.waitFor(() => expect(restarted.host.querySelector<HTMLTextAreaElement>('.test-editor')?.value).toBe(expected))
    await enter(restarted.host, L3)
    save(restarted.host)
    await vi.waitFor(() => expect(buffer).toBeNull())
    expect(scenario.pendingDraft).toBe(L3)
    emitAccess('online')
    restarted.host.querySelector<HTMLButtonElement>('.desktop-sync-status')!.click()
    const sync = await vi.waitFor(() => {
      const candidate = button(restarted.host, '立即同步')
      expect(candidate).toBeDefined()
      return candidate!
    })
    const beforeSync = mock.invoke.mock.calls.length
    sync.click()
    await vi.waitFor(() => {
      expect(scenario.remoteContent).toBe(L3)
      expect(mock.invoke.mock.calls.slice(beforeSync)).toContainEqual(['list_conflicts', { workspaceId: ws }])
    })
    expect(pending).toBe(0)
    // Only the initial save and the subsequent offline save used the generic PUT route.
    expect(mock.invoke.mock.calls.filter(([command, args]) =>
      command === 'api_request' && args.method === 'PUT').map(([, args]) => args.path)).toEqual([
      `/v1/workspaces/${ws}/files/draft.md`, `/v1/workspaces/${ws}/files/draft.md`, `/v1/workspaces/${ws}/files/Moved.md`,
    ])
  })

  it.each(['missing', 'mismatch', 'deleted'] as const)('keeps the draft and disables both choices when node identity is %s', async problem => {
    const scenario = recovery = new SaveConflictScenario()
    const { host } = await mount()
    await openDraft(host)
    await enter(host, L1)
    save(host)
    await vi.waitFor(() => expect(buffer).toBeNull())
    await enter(host, L2)
    scenario.remoteMoved = true
    scenario.identityError = problem
    emitAccess('online')
    save(host)
    await vi.waitFor(() => {
      expect(host.textContent).toContain('无法确认服务器上的同一文档')
      expect(button(host, '使用服务器最新版本覆盖本地')?.disabled).toBe(true)
      expect(button(host, '保留我的修改并覆盖保存')?.disabled).toBe(true)
      expect(buffer?.content).toBe(L2)
    })
    button(host, '回到编辑器手动合并')!.click()
    expect(host.querySelector<HTMLTextAreaElement>('.test-editor')?.value).toBe(L2)
    expect(mock.invoke.mock.calls.some(([command]) => command === 'resolve_save_conflict')).toBe(false)
  })

})
