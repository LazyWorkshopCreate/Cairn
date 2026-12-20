import type { BlockDiff } from '../revisions'

const DIFF_STYLE_ATTR = 'data-kb-diff-style'
const DIFF_CLASSES = ['kb-diff-added', 'kb-diff-removed', 'kb-diff-modified', 'kb-diff-active'] as const

const DIFF_CSS = `
[data-kb-block].kb-diff-added {
  border-left: 3px solid #1a7f37;
  background-color: rgba(46, 160, 67, 0.10);
  padding-left: 8px;
  border-radius: 3px;
}
[data-kb-block].kb-diff-removed {
  border-left: 3px solid #cf222e;
  background-color: rgba(248, 81, 73, 0.10);
  padding-left: 8px;
  border-radius: 3px;
}
[data-kb-block].kb-diff-modified {
  border-left: 3px solid #bf8700;
  background-color: rgba(210, 153, 34, 0.11);
  padding-left: 8px;
  border-radius: 3px;
}
[data-kb-block].kb-diff-active {
  outline: 2px solid #0969da;
  outline-offset: 2px;
}
`

function ensureDiffStyle(doc: Document): void {
  if (doc.head?.querySelector(`style[${DIFF_STYLE_ATTR}]`) || doc.querySelector(`style[${DIFF_STYLE_ATTR}]`)) {
    return
  }
  const style = doc.createElement('style')
  style.setAttribute(DIFF_STYLE_ATTR, '1')
  style.textContent = DIFF_CSS
  ;(doc.head ?? doc.documentElement)?.appendChild(style)
}

export function highlightDiffBlocksInFrame(
  frame: HTMLIFrameElement | null,
  side: 'base' | 'target',
  blockDiffs: readonly BlockDiff[],
): void {
  const doc = frame?.contentDocument
  if (!doc) return
  ensureDiffStyle(doc)

  doc.querySelectorAll<HTMLElement>('[data-kb-block]').forEach(el => {
    DIFF_CLASSES.forEach(cls => { el.classList.remove(cls) })
  })

  for (const diff of blockDiffs) {
    const key = side === 'base' ? diff.baseBlockKey : diff.targetBlockKey
    if (!key) continue
    const el = doc.querySelector<HTMLElement>(`[data-kb-block="${CSS.escape(key)}"]`)
    if (!el) continue
    if (diff.changeType === 'added') el.classList.add('kb-diff-added')
    else if (diff.changeType === 'removed') el.classList.add('kb-diff-removed')
    else el.classList.add('kb-diff-modified')
  }
}

export function scrollToDiffBlock(
  frame: HTMLIFrameElement | null,
  blockKey: string | null,
): boolean {
  const doc = frame?.contentDocument
  if (!doc || !blockKey) return false
  doc.querySelectorAll<HTMLElement>('.kb-diff-active').forEach(el => {
    el.classList.remove('kb-diff-active')
  })
  const target = doc.querySelector<HTMLElement>(`[data-kb-block="${CSS.escape(blockKey)}"]`)
  if (!target) return false
  target.classList.add('kb-diff-active')
  target.scrollIntoView({ behavior: 'smooth', block: 'center' })
  return true
}

/**
 * 历史快照中的相对图片引用以工作空间当前最新资源解析（D1），
 * 若文档中包含图片节点或已被清理的缺失资源占位卡片，返回提示标志以便宿主展示清晰提示条。
 */
export function hasRelativeHistoricalAssets(doc: Document | null | undefined): boolean {
  if (!doc) return false
  return Boolean(doc.querySelector('img[src], .knowledge-missing-asset, video[src], audio[src]'))
}
