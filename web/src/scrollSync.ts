export type ScrollSyncSide = 'source' | 'preview'

export interface ScrollableElement {
  scrollTop: number
  scrollHeight: number
  clientHeight: number
}

export function clampScrollRatio(ratio: number): number {
  return Number.isFinite(ratio) ? Math.max(0, Math.min(1, ratio)) : 0
}

export function elementScrollRatio(el: ScrollableElement | null | undefined): number {
  if (!el) return 0
  const available = el.scrollHeight - el.clientHeight
  return available > 0 ? clampScrollRatio(el.scrollTop / available) : 0
}

export function setElementScrollRatio(el: ScrollableElement | null | undefined, ratio: number): boolean {
  if (!el) return false
  const target = clampScrollRatio(ratio) * Math.max(0, el.scrollHeight - el.clientHeight)
  if (Math.abs(el.scrollTop - target) <= 1) return false
  el.scrollTop = target
  return true
}

export function createScrollSyncController(
  onSync: (target: ScrollSyncSide, ratio: number) => boolean | void,
  releaseMs = 120,
) {
  let leader: ScrollSyncSide | null = null
  let timer: ReturnType<typeof setTimeout> | null = null

  function clearLeaderLater() {
    if (timer !== null) clearTimeout(timer)
    timer = setTimeout(() => {
      leader = null
      timer = null
    }, releaseMs)
  }

  function onScroll(origin: ScrollSyncSide, ratio: number): boolean {
    if (leader !== null && leader !== origin) return false
    leader = origin
    clearLeaderLater()
    onSync(origin === 'source' ? 'preview' : 'source', clampScrollRatio(ratio))
    return true
  }

  function syncNow(origin: ScrollSyncSide, ratio: number): boolean {
    const changed = onSync(origin === 'source' ? 'preview' : 'source', clampScrollRatio(ratio))
    if (changed === false) return false
    leader = origin
    clearLeaderLater()
    return true
  }

  function dispose(): void {
    if (timer !== null) {
      clearTimeout(timer)
      timer = null
    }
    leader = null
  }

  return { onScroll, syncNow, reset: dispose, dispose }
}
