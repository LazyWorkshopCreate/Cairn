import { readFileSync } from 'node:fs'
import { resolve } from 'node:path'
import { describe, expect, it } from 'vitest'
import { AbortableGeneration, TreeGenerationGuard } from './requestGuards'

describe('WorkbenchView async race guards (SOL-R1-22)', () => {
  it('rejects in-flight tree responses from a previous workspace', () => {
    const guard = new TreeGenerationGuard()
    guard.setWorkspace('ws-a')
    const oldToken = guard.token()

    guard.setWorkspace('ws-b')
    expect(guard.isCurrent(oldToken)).toBe(false)
    expect(guard.isCurrent(guard.token())).toBe(true)
  })

  it('invalidates in-flight tree responses on an explicit tree rebuild', () => {
    const guard = new TreeGenerationGuard()
    guard.setWorkspace('ws-a')
    const token = guard.token()
    guard.invalidate()
    expect(guard.isCurrent(token)).toBe(false)
    expect(guard.isCurrent(guard.token())).toBe(true)
  })

  it('aborts a superseded preview refresh and rejects its generation', () => {
    const refresher = new AbortableGeneration()
    const first = refresher.begin()
    expect(first.signal.aborted).toBe(false)

    const second = refresher.begin()
    expect(first.signal.aborted).toBe(true)
    expect(refresher.isCurrent(first.generation)).toBe(false)
    expect(refresher.isCurrent(second.generation)).toBe(true)
  })

  it('cancels in-flight preview refreshes on unmount', () => {
    const refresher = new AbortableGeneration()
    const ticket = refresher.begin()
    refresher.cancel()
    expect(ticket.signal.aborted).toBe(true)
    expect(refresher.isCurrent(ticket.generation)).toBe(false)
  })

  it('wires guards into WorkbenchView tree fetches, deep-link re-resolve and preview image aborts', () => {
    const source = readFileSync(resolve(__dirname, '../WorkbenchView.vue'), 'utf8')
    // 树懒加载在 await 之后必须校验代次，旧空间响应不得写回 rootId / loadedNodePaths。
    expect(source).toMatch(/const token = treeGuard\.token\(\)[\s\S]{0,1200}?await api<\{ parentId: string; nodes:/)
    expect(source).toMatch(/if \(!treeGuard\.isCurrent\(token\)\) \{ resolve\(\[\]\); return \}/)
    // 深链打开失败时必须绕过缓存做一次权威解析。
    expect(source).toContain('resolveNodePath(workspaceId.value, fileId, { authoritative: true })')
    expect(source).toMatch(/async function resolveNodePath\([\s\S]{0,400}?authoritative\?: boolean/)
    // 深链只使用 GetNode 返回的权威 path，不再相信 URL 里的过期提示路径（SOL-R2-04）。
    expect(source).toContain('canonicalDeepLinkPath(detail)')
    expect(source).not.toContain('hintedPath')
    // 读取正文时按响应头绑定节点身份，位置变化不得把别的文件绑定到当前节点。
    expect(source).toContain('readSelectedNodeSource(node, workspaceId.value, raw, fileUrl, node.id)')
    // 预览图片刷新使用 AbortController 并在卸载时取消。
    expect(source).toContain('previewImageRefresher.begin()')
    expect(source).toContain('previewImageRefresher.cancel()')
    expect(source).toContain('collectPreviewImageMap(')
  })
})
