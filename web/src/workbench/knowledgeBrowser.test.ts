import { afterEach, describe, expect, it, vi } from 'vitest'
import { effectScope, nextTick, ref, type EffectScope } from 'vue'
import { api, type FileNode } from '../api'
import { createFileLevels } from './fileLevels'
import { BROWSE_PREFERENCE, readBrowseMode, useKnowledgeBrowser } from './useKnowledgeBrowser'
import { rememberPreviewPosition } from './readingPosition'

vi.mock('../api', async original => ({
  ...await original<typeof import('../api')>(),
  api: vi.fn(),
}))

const mockApi = vi.mocked(api)
const scopes: EffectScope[] = []
function item(id: string, name: string, hasChildren = false) {
  return { id, name, kind: 1, description: '', tags: [], treeVersion: 0, currentRevisionId: id, hasChildren }
}
const top = item('p', '目录.md', true)
const child = item('a', 'One.md')
const roots = { parentId: 'root', nodes: [top] }
const level = { parentId: 'p', nodes: [child, item('b', 'Two.md', true)] }
const opened: FileNode = { ...child, parentId: 'p', path: '目录.md/One.md', isLeaf: true }

function defer<T>() {
  let fulfill!: (value: T) => void
  let reject!: (reason: unknown) => void
  const promise = new Promise<T>((ok, fail) => { fulfill = ok; reject = fail })
  return { promise, fulfill, reject }
}

function setup(node: FileNode | null = null) {
  const levels = createFileLevels('ws')
  const scope = effectScope()
  scopes.push(scope)
  const selected = ref(node)
  const visible = ref(true)
  const browser = scope.run(() => useKnowledgeBrowser(levels, selected, visible))!
  return { levels, selected, visible, browser }
}
async function flush() {
  await nextTick()
  await new Promise(resolve => setTimeout(resolve, 0))
}

afterEach(() => {
  while (scopes.length) scopes.pop()?.stop()
  vi.unstubAllGlobals()
  vi.restoreAllMocks()
  mockApi.mockReset()
  localStorage.removeItem(BROWSE_PREFERENCE)
})

describe('shared lazy levels', () => {
  it('merges pending reads, keeps server order and shares settled results between tree and summary', async () => {
    const levels = createFileLevels('ws')
    const queued = defer<typeof roots>()
    mockApi.mockReturnValueOnce(queued.promise).mockResolvedValueOnce(level)
    const first = levels.read(null)
    expect(levels.read(null)).toBe(first)
    queued.fulfill(roots)
    const parent = (await first)![0]
    expect(parent).toMatchObject({ path: '目录.md', parentId: 'root', isLeaf: false })
    const nodes = await levels.read(parent)
    expect(nodes?.map(row => row.path)).toEqual(['目录.md/One.md', '目录.md/Two.md'])
    expect(await levels.read(parent)).toBe(nodes)
    expect(await levels.resolve(parent)).toBe(parent)
    expect(mockApi).toHaveBeenCalledTimes(2)
  })

  it('ignores a late success on refresh and a late error after switching spaces', async () => {
    const levels = createFileLevels('ws')
    const first = defer<typeof roots>()
    const second = defer<typeof roots>()
    mockApi.mockReturnValueOnce(first.promise).mockReturnValueOnce(second.promise)
      .mockResolvedValueOnce({ parentId: 'new', nodes: [child] })
    const old = levels.read(null)
    levels.reset('ws')
    const failed = levels.read(null)
    levels.reset('next')
    const active = levels.read(null)
    await active
    first.fulfill(roots)
    second.reject(new Error('old failure'))
    expect(await old).toBeNull()
    expect(await failed).toBeNull()
    expect(levels.read(null)).toBe(active)
    expect(levels.rootId.value).toBe('new')
    expect(levels.lookup('p')).toBeUndefined()
    expect(levels.lookup('a')?.parentId).toBe('new')
  })

  it('rejects a mismatched parent and retries without reusing failed requests', async () => {
    const levels = createFileLevels('ws')
    mockApi.mockResolvedValueOnce(roots).mockResolvedValueOnce(level)
    const parent = { id: 'p', path: '目录.md' }
    await expect(levels.read(parent)).rejects.toThrow(/目录已变化/)
    expect(levels.lookup('p')).toBeUndefined()
    expect(await levels.read(parent)).toHaveLength(2)
  })
})

describe('knowledge browsing preference and scope', () => {
  it('reads only the two supported preferences and writes only when explicitly changed', async () => {
    const write = vi.fn()
    vi.stubGlobal('localStorage', { getItem: () => 'invalid', setItem: write })
    mockApi.mockResolvedValue(roots)
    const { browser, visible } = setup()
    expect(browser.mode).toBe('tree')
    browser.choose('tree')
    expect(write).not.toHaveBeenCalled()
    browser.choose('summary')
    await flush()
    browser.filter = 'private keyword'
    visible.value = false
    await flush()
    visible.value = true
    await flush()
    browser.choose('summary')
    expect(write.mock.calls).toEqual([[BROWSE_PREFERENCE, 'summary']])
    browser.choose('tree')
    expect(write).toHaveBeenLastCalledWith(BROWSE_PREFERENCE, 'tree')
  })

  it('retains the in-memory choice and reports a denied storage write', () => {
    const blocked = () => { throw new Error('blocked') }
    vi.stubGlobal('localStorage', { getItem: blocked, setItem: blocked })
    expect(readBrowseMode()).toBe('tree')
    const { browser } = setup()
    browser.choose('summary')
    expect(browser.summary).toBe(true)
    expect(browser.notice).toContain('无法记住')
  })

  it('starts beside the open document, restores a local filter, locates it and never opens another row', async () => {
    mockApi.mockResolvedValueOnce(roots).mockResolvedValueOnce(level)
    const { levels, selected, browser } = setup(opened)
    await levels.read(null)
    await levels.read({ id: 'p', path: '目录.md' })
    browser.choose('summary')
    await flush()
    expect(browser.title).toBe('目录.md')
    browser.filter = '  tWO '
    expect(browser.filtered.map(row => row.id)).toEqual(['b'])
    expect(browser.hidden).toBe(true)
    browser.choose('tree')
    await flush()
    browser.choose('summary')
    await flush()
    expect(browser.filter).toBe('  tWO ')
    browser.locate()
    expect(browser.hidden).toBe(false)
    expect(browser.filtered).toHaveLength(2)
    await browser.parent()
    await flush()
    expect(browser.location).toBeNull()
    expect(selected.value?.id).toBe('a')
    expect(mockApi).toHaveBeenCalledTimes(2)
  })

  it('distinguishes nested folders from readable parent documents', async () => {
    const folder = { ...item('folder', '资料', true), kind: 0 }
    mockApi.mockResolvedValueOnce(roots).mockResolvedValueOnce({ parentId: 'p', nodes: [folder] })
      .mockResolvedValueOnce({ parentId: 'folder', nodes: [] })
    const { browser } = setup()
    browser.choose('summary')
    await flush()
    browser.enter(browser.filtered[0])
    await flush()
    expect(browser.location?.kind).toBe(1)
    browser.enter(browser.filtered[0])
    await flush()
    expect(browser.location?.kind).toBe(0)
    const open = vi.fn()
    await browser.parent(open)
    expect(open).not.toHaveBeenCalled()
    expect(browser.location?.id).toBe('folder')
    await browser.parent()
    expect(browser.location?.kind).toBe(1)
    await browser.parent(open)
    expect(open).toHaveBeenCalledWith(expect.objectContaining({ id: 'p' }))
  })

  it('resolves the parent of a cold nested link once without dropping the list or filter', async () => {
    const detail = defer<FileNode>()
    const nested = { ...opened, path: '路线/目录.md/One.md' }
    mockApi.mockResolvedValueOnce(level).mockReturnValueOnce(detail.promise)
    localStorage.setItem(BROWSE_PREFERENCE, 'summary')
    const { browser, levels } = setup(nested)
    await flush()
    expect(browser.filtered).toHaveLength(2)
    browser.filter = 'One'
    const pending = levels.resolve(browser.location!)
    expect(mockApi).toHaveBeenCalledTimes(2)
    expect(mockApi.mock.calls[1][0]).toBe('/v1/workspaces/ws/files/nodes/p')
    detail.fulfill({ ...opened, id: 'p', name: '目录.md', path: '路线/目录.md', parentId: 'folder' })
    await pending
    await flush()
    expect(browser.location?.kind).toBe(1)
    expect(browser.filter).toBe('One')
    const open = vi.fn()
    await browser.parent(open)
    expect(open).toHaveBeenCalledWith(expect.objectContaining({ id: 'p', path: '路线/目录.md' }))
    expect(mockApi).toHaveBeenCalledTimes(2)
  })

  it('keeps old scope completions and errors out of the current directory, clears state on space change', async () => {
    const earlier = defer<typeof level>()
    const earlierError = defer<typeof level>()
    mockApi.mockReturnValueOnce(earlier.promise).mockReturnValueOnce(earlierError.promise)
      .mockResolvedValueOnce(roots).mockResolvedValueOnce({ parentId: 'new', nodes: [] })
    localStorage.setItem(BROWSE_PREFERENCE, 'summary')
    const { levels, browser, selected } = setup(opened)
    browser.enter({ id: 'q', path: '其他.md' })
    browser.enter(null)
    await flush()
    earlier.fulfill(level)
    earlierError.reject(new Error('superseded'))
    await flush()
    expect(browser.loading).toBe(false)
    expect(browser.failure).toBe('')
    expect(browser.filtered.map(row => row.id)).toEqual(['p'])
    browser.filter = '私密'
    selected.value = null
    levels.reset('next')
    browser.refresh(true)
    await flush()
    expect(browser.filter).toBe('')
    expect(browser.filtered).toEqual([])
    expect(browser.mode).toBe('summary')
    expect(levels.rootId.value).toBe('new')
  })

  it('treats folders as the active container instead of hidden items and locates folders directly', async () => {
    const folder: FileNode = { ...item('folder', '资料', true), kind: 0, parentId: 'root', path: '资料', isLeaf: false }
    mockApi.mockResolvedValueOnce({ parentId: 'root', nodes: [folder] })
      .mockResolvedValueOnce({ parentId: 'folder', nodes: [] })
    localStorage.setItem(BROWSE_PREFERENCE, 'summary')
    const { browser } = setup(folder)
    await flush()
    expect(browser.location?.id).toBe('folder')
    expect(browser.hidden).toBe(false)
    browser.enter(null)
    await flush()
    expect(browser.hidden).toBe(true)
    browser.locate()
    await flush()
    expect(browser.location?.id).toBe('folder')
    expect(browser.hidden).toBe(false)
  })

  it('keeps visible All Files rows when refreshing and separates parent failures from list failures', async () => {
    const file = { id: 'a', name: 'One.md', kind: 1, description: '', tags: [], sortOrder: 0, treeVersion: 0, parentId: 'p', currentRevisionId: 'r1', revision: { id: 'r1' } }
    const rootFolder = { id: 'root', name: '', kind: 0, description: '', tags: [], sortOrder: 0, treeVersion: 0, parentId: null, currentRevisionId: null, revision: null }
    const parentNode = { id: 'p', name: '目录.md', kind: 1, description: '', tags: [], sortOrder: 0, treeVersion: 0, parentId: 'root', currentRevisionId: 'r0', revision: { id: 'r0' } }
    mockApi.mockImplementation(async (url: string) => {
      if (url.endsWith('/sync/manifest')) return { workspaceId: 'ws', nodes: [rootFolder, parentNode, file] }
      if (url.endsWith('/files/nodes/p')) throw new Error('parent temporarily unreachable')
      if (url.includes('parentId=p')) return level
      return roots
    })
    localStorage.setItem(BROWSE_PREFERENCE, 'summary')
    const { browser } = setup(opened)
    await flush()
    await browser.showAll()
    await flush()
    expect(browser.filtered.map(r => r.id)).toEqual(['p', 'a'])
    browser.refresh(false)
    expect(browser.stale).toBe(true)
    expect(browser.filtered.map(r => r.id)).toEqual(['p', 'a'])
    expect(browser.hidden).toBe(false)

    browser.enter({ id: 'p', path: '目录.md' })
    await flush()
    await browser.parent()
    expect(browser.failure).toBe('')
    expect(browser.parentFailure).toContain('parent temporarily unreachable')
    expect(browser.filtered).toHaveLength(2)
    browser.clearParentFailure()
    expect(browser.parentFailure).toBe('')
  })
})

it('restores the same visible preview block, falling back to a ratio for detached blocks', () => {
  const doc = document.implementation.createHTMLDocument('preview')
  doc.body.innerHTML = '<article class="knowledge-preview"><p>锚点</p></article>'
  const scroller = doc.documentElement
  Object.defineProperty(scroller, 'scrollHeight', { value: 1400, configurable: true })
  Object.defineProperty(scroller, 'clientHeight', { value: 400, configurable: true })
  Object.defineProperty(doc, 'scrollingElement', { value: scroller })
  scroller.scrollTop = 400
  const block = doc.querySelector('p')!
  vi.spyOn(block, 'getBoundingClientRect')
    .mockReturnValueOnce(new DOMRect(0, -15, 240, 40))
    .mockReturnValue(new DOMRect(0, 25, 240, 40))
  const restore = rememberPreviewPosition(doc)
  restore?.()
  expect(scroller.scrollTop).toBe(440)
  block.remove()
  Object.defineProperty(scroller, 'scrollHeight', { value: 2400 })
  restore?.()
  expect(scroller.scrollTop).toBe(800)
})

it('uses quick scan fallback for un-anchored headings and diagrams', () => {
  const doc = document.implementation.createHTMLDocument('preview')
  doc.body.innerHTML = '<article class="knowledge-preview"><figure><img alt="图"/></figure></article>'
  const scroller = doc.documentElement
  Object.defineProperty(scroller, 'scrollHeight', { value: 1200, configurable: true })
  Object.defineProperty(scroller, 'clientHeight', { value: 400, configurable: true })
  Object.defineProperty(doc, 'scrollingElement', { value: scroller })
  Object.defineProperty(doc, 'elementFromPoint', { value: () => null, configurable: true })
  scroller.scrollTop = 200
  const fig = doc.querySelector('figure')!
  vi.spyOn(fig, 'getBoundingClientRect')
    .mockReturnValueOnce(new DOMRect(0, 10, 240, 120))
    .mockReturnValue(new DOMRect(0, 60, 240, 120))
  const restore = rememberPreviewPosition(doc, true)
  restore?.()
  expect(scroller.scrollTop).toBe(250)
})
