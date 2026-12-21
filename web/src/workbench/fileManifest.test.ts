import { afterEach, describe, expect, it, vi } from 'vitest'
import { effectScope, nextTick, ref, type EffectScope } from 'vue'
import { api, ApiError, type FileNode } from '../api'
import { createFileLevels } from './fileLevels'
import { manifestFiles, readManifestFiles } from './fileManifest'
import { useKnowledgeBrowser } from './useKnowledgeBrowser'

vi.mock('../api', async original => ({ ...await original<typeof import('../api')>(), api: vi.fn() }))
const mockApi = vi.mocked(api)
type Node = Parameters<typeof manifestFiles>[0]['nodes'][number]
function node(id: string, parentId: string | null, name: string, kind = 1): Node {
  return {
    id, parentId, name, kind, sortOrder: 0, treeVersion: 1, tags: [], description: '',
    currentRevisionId: kind ? 'rev' : null, revision: kind ? { id: 'rev' } : null,
  }
}
const root = node('r', null, '', 0)
const dir = node('dir', 'r', '目录', 0)
const local = node('a', 'r', '笔记.md')
const nested = node('b', 'dir', '笔记.md')
const child = node('c', 'b', '子页.md')
const manifest = { workspaceId: 'ws', nodes: [nested, child, dir, local, root] }
const current = { ...local, path: '笔记.md', isLeaf: true, parentId: 'r' }

const scopes: EffectScope[] = []
function setup() {
  const scope = effectScope()
  scopes.push(scope)
  const offline = ref(false)
  const selected = ref<FileNode | null>(null)
  const levels = createFileLevels('ws')
  const browser = scope.run(() => useKnowledgeBrowser(levels, selected, ref(true), offline))!
  return { scope, browser, levels, selected, offline }
}
async function tick() {
  await nextTick()
  await new Promise(resolve => setTimeout(resolve, 0))
}
afterEach(() => {
  while (scopes.length) scopes.pop()?.stop()
  mockApi.mockReset()
  localStorage.clear()
})

describe('server manifest navigation', () => {
  it('keeps tree order, supports document children and disambiguates names without mutating the source', () => {
    const items = manifestFiles(manifest, 'ws')
    expect(items.map(row => row.path)).toEqual(['目录/笔记.md', '目录/笔记.md/子页.md', '笔记.md'])
    expect(items[0]).toMatchObject({ parentId: 'dir', id: 'b', isLeaf: false })
    expect(items[1].isLeaf).toBe(true)
    expect(items[0]).not.toHaveProperty('revision')
    expect(nested).not.toHaveProperty('path')
    expect(manifestFiles({ workspaceId: 'ws', nodes: [root] }, 'ws')).toHaveLength(0)
  })

  it('keeps generated text separate and uses only a current, matching revision', () => {
    const generated = { summary: '  服务端摘要  ' }
    const nodes = [
      root, { ...local, generated, description: '人工说明' },
      { ...nested, parentId: 'r', name: '过期', generated, revision: { id: 'old' } },
      { ...child, parentId: 'r', generated, revision: null },
    ]
    const [safe, stale, unknown] = manifestFiles({ ...manifest, nodes }, 'ws')
    expect(safe).toMatchObject({ description: '人工说明', generatedSummary: '服务端摘要' })
    expect(stale.generatedSummary).toBeUndefined()
    expect(unknown.generatedSummary).toBeUndefined()
  })

  it('rejects partial, cross-workspace, ambiguous, cyclic and over-depth results', () => {
    expect(() => manifestFiles(manifest, 'other')).toThrow(/不一致/)
    for (const nodes of [
      [], [root, nested], [root, root], [root, local, local],
      [root, node('inner', 'inner', '环.md')], [root, node('1', '2', '甲.md'), node('2', '1', '乙.md')],
      [root, node('1', 'r', '../上层.md')], [root, node('x', 'r', '图片.png', 3), node('y', 'x', '非法.md')],
    ]) {
      expect(() => manifestFiles({ ...manifest, nodes }, 'ws')).toThrow(/不完整/)
    }
    const chain = Array.from({ length: 65 }, (_, i) => node(String(i), i ? String(i - 1) : 'r', '层.md'))
    expect(manifestFiles({ ...manifest, nodes: [root, ...chain.slice(0, 64)] }, 'ws')).toHaveLength(64)
    expect(() => manifestFiles({ ...manifest, nodes: [root, ...chain] }, 'ws')).toThrow(/不完整/)
  })

  it('turns server and IPC size limits into actionable guidance', async () => {
    for (const failure of [new ApiError(413, 'too large'), '服务端返回内容超过 12 MB 本地交互上限']) {
      mockApi.mockRejectedValueOnce(failure)
      await expect(readManifestFiles('ws', new AbortController().signal)).rejects.toThrow('请按目录浏览或使用搜索')
    }
  })

  it('reads only on explicit request, keeps local selection and filter and requires refresh on invalidation', async () => {
    mockApi.mockResolvedValueOnce({ parentId: 'r', nodes: [] }).mockResolvedValue(manifest)
    const { browser, selected } = setup()
    browser.choose('summary')
    await tick()
    expect(mockApi).toHaveBeenCalledTimes(1)
    expect(mockApi).toHaveBeenLastCalledWith('/v1/workspaces/ws/files/tree')
    await Promise.all([browser.showAll(), browser.showAll()])
    expect(mockApi).toHaveBeenCalledTimes(2)
    expect(mockApi).toHaveBeenLastCalledWith('/v1/workspaces/ws/sync/manifest', expect.objectContaining({
      networkOnly: true, signal: expect.any(AbortSignal), cache: 'no-store',
    }))
    browser.filter = '笔记'
    expect(browser.filtered.map(row => row.id)).toEqual(['b', 'a'])
    selected.value = current
    await tick()
    browser.choose('tree')
    await tick()
    browser.choose('summary')
    await tick()
    expect(browser.all).toBe(true)
    expect(browser.filter).toBe('笔记')
    browser.refresh()
    expect(browser.stale).toBe(true)
    expect(browser.filtered).toHaveLength(2)
    expect(browser.hidden).toBe(false)
    expect(mockApi).toHaveBeenCalledTimes(2)
    browser.retry()
    await tick()
    expect(mockApi).toHaveBeenCalledTimes(3)
    expect(browser.filtered).toHaveLength(2)
  })

  it('cancels work during navigation and ignores results after a switch even if the transport ignores abort', async () => {
    for (const exit of ['area', 'space', 'unmount', 'offline']) {
      localStorage.clear()
      const { browser, levels, scope, offline } = setup()
      let finish!: (result: typeof manifest) => void
      mockApi.mockResolvedValueOnce({ parentId: 'r', nodes: [] })
        .mockImplementationOnce(() => new Promise(resolve => { finish = resolve }))
        .mockResolvedValue({ parentId: 'next', nodes: [] })
      browser.choose('summary')
      await tick()
      const pending = browser.showAll()
      const signal = mockApi.mock.lastCall![1]!.signal!
      if (exit === 'area') browser.choose('tree')
      if (exit === 'space') { levels.reset('next'); browser.refresh(true) }
      if (exit === 'unmount') scope.stop()
      if (exit === 'offline') offline.value = true
      await tick()
      expect(signal.aborted).toBe(true)
      finish(manifest)
      await pending
      expect(browser.failure).toBe('')
      expect(browser.filtered).toHaveLength(0)
      expect(browser.loading).toBe(false)
    }
  })

  it('leaves the full list on disconnection without reloading it on reconnect', async () => {
    const { browser, offline } = setup()
    mockApi.mockResolvedValueOnce({ parentId: 'r', nodes: [] }).mockResolvedValue(manifest)
    browser.choose('summary')
    await tick()
    await browser.showAll()
    offline.value = true
    await tick()
    expect(browser.summary).toBe(true)
    expect(browser.all).toBe(false)
    expect(browser.notice).toContain('已离线')
    await browser.showAll()
    offline.value = false
    await tick()
    expect(browser.notice).toBe('')
    expect(mockApi).toHaveBeenCalledTimes(2)
  })
})
