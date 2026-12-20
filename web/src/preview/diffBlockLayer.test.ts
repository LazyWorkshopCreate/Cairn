import { describe, expect, it, vi } from 'vitest'
import {
  hasRelativeHistoricalAssets,
  highlightDiffBlocksInFrame,
  scrollToDiffBlock,
} from './diffBlockLayer'
import type { BlockDiff } from '../revisions'

describe('diffBlockLayer', () => {
  it('highlights added, removed, and modified blocks on base and target iframes', () => {
    const baseDoc = document.implementation.createHTMLDocument('base')
    baseDoc.body.innerHTML =
      '<article><h1 data-kb-block="b1">旧标题</h1><p data-kb-block="b2">将删除</p></article>'
    const targetDoc = document.implementation.createHTMLDocument('target')
    targetDoc.body.innerHTML =
      '<article><h1 data-kb-block="t1">新标题</h1><p data-kb-block="t2">新增段落</p></article>'

    const baseFrame = { contentDocument: baseDoc } as unknown as HTMLIFrameElement
    const targetFrame = { contentDocument: targetDoc } as unknown as HTMLIFrameElement

    const diffs: BlockDiff[] = [
      { changeType: 'modified', baseBlockKey: 'b1', targetBlockKey: 't1', label: '标题变更' },
      { changeType: 'removed', baseBlockKey: 'b2', targetBlockKey: null, label: '删除段落' },
      { changeType: 'added', baseBlockKey: null, targetBlockKey: 't2', label: '新增段落' },
    ]

    highlightDiffBlocksInFrame(baseFrame, 'base', diffs)
    highlightDiffBlocksInFrame(targetFrame, 'target', diffs)

    expect(baseDoc.querySelector('[data-kb-diff-style="1"]')).not.toBeNull()
    expect(baseDoc.querySelector('[data-kb-block="b1"]')?.classList.contains('kb-diff-modified')).toBe(true)
    expect(baseDoc.querySelector('[data-kb-block="b2"]')?.classList.contains('kb-diff-removed')).toBe(true)

    expect(targetDoc.querySelector('[data-kb-block="t1"]')?.classList.contains('kb-diff-modified')).toBe(true)
    expect(targetDoc.querySelector('[data-kb-block="t2"]')?.classList.contains('kb-diff-added')).toBe(true)

    const targetEl = targetDoc.querySelector<HTMLElement>('[data-kb-block="t2"]')!
    const scrollIntoViewMock = vi.fn()
    targetEl.scrollIntoView = scrollIntoViewMock
    expect(scrollToDiffBlock(targetFrame, 't2')).toBe(true)
    expect(targetEl.classList.contains('kb-diff-active')).toBe(true)
    expect(scrollIntoViewMock).toHaveBeenCalledOnce()
  })

  it('detects historical images and missing assets for relative asset caveats (VH-15)', () => {
    const plainDoc = document.implementation.createHTMLDocument('plain')
    plainDoc.body.innerHTML = '<article><h1>Only text</h1><p>Paragraph</p></article>'
    expect(hasRelativeHistoricalAssets(plainDoc)).toBe(false)

    const imageDoc = document.implementation.createHTMLDocument('image')
    imageDoc.body.innerHTML = '<article><img src="/v1/workspaces/w1/files/img.png" alt="photo" /></article>'
    expect(hasRelativeHistoricalAssets(imageDoc)).toBe(true)

    const missingAssetDoc = document.implementation.createHTMLDocument('missing')
    missingAssetDoc.body.innerHTML = '<article><div class="knowledge-missing-asset">missing</div></article>'
    expect(hasRelativeHistoricalAssets(missingAssetDoc)).toBe(true)
  })
})
