import type { ClientRectLike } from './annotationLayer'

export interface FloatingBoxSize {
  width: number
  height: number
}

/**
 * 计算浮层气泡在宿主视口坐标系下的固定定位：
 * 优先贴着目标选区下方展示；空间不足时自动翻转到上方，并钳制左右边界不溢出视口。
 */
export function computeFloatingPosition(
  rect: ClientRectLike | undefined,
  box: FloatingBoxSize,
  viewport: { width: number; height: number } = {
    width: typeof window !== 'undefined' ? window.innerWidth : 1280,
    height: typeof window !== 'undefined' ? window.innerHeight : 800,
  },
  margin = 10,
): { left: number; top: number } {
  if (!rect || (rect.width === 0 && rect.height === 0 && rect.left === 0 && rect.top === 0)) {
    return {
      left: Math.max(margin, Math.round((viewport.width - box.width) / 2)),
      top: 96,
    }
  }
  const gap = 8
  const spaceBelow = viewport.height - rect.bottom - margin
  const fitsBelow = spaceBelow >= box.height + gap
  const fitsAbove = rect.top - margin >= box.height + gap
  let top = fitsBelow || !fitsAbove ? rect.bottom + gap : rect.top - box.height - gap
  top = Math.max(margin, Math.min(viewport.height - box.height - margin, top))

  const centerX = rect.left + rect.width / 2
  const rawLeft = centerX - box.width / 2
  const left = Math.max(margin, Math.min(viewport.width - box.width - margin, rawLeft))
  return { left: Math.round(left), top: Math.round(top) }
}
