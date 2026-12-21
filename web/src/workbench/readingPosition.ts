import { elementScrollRatio, setElementScrollRatio } from '../scrollSync'

const selector = '.knowledge-preview :is([data-kb-block],h1,h2,h3,h4,h5,h6,p,pre,li,table,blockquote,figure,dl,.preview-zoomable-diagram,.preview-zoomable-image)'

/** 只接收应用托管的静态预览文档，绝不进入隔离的交互 HTML 或媒体查看器。 */
export function rememberPreviewPosition(doc: Document | null, quick = false) {
  const scroller = doc?.scrollingElement ?? doc?.documentElement
  if (!doc || !scroller?.clientHeight) return
  const ratio = elementScrollRatio(scroller)
  let anchor: HTMLElement | undefined
  let top = 0
  // 滚动时只对视口顶部做命中测试，避免每帧遍历整篇长文。
  if (quick) {
    for (const y of [1, 12, 28, 48, 80]) {
      const block = doc.elementFromPoint?.(scroller.clientWidth / 2, y)?.closest<HTMLElement>(selector)
      if (block) {
        anchor = block
        top = block.getBoundingClientRect().top
        break
      }
    }
  }
  if (!anchor) {
    for (const block of doc.querySelectorAll<HTMLElement>(selector)) {
      const box = block.getBoundingClientRect()
      if (box.bottom <= 0 || !box.height) continue
      if (box.top < scroller.clientHeight) {
        anchor = block
        top = box.top
      }
      break
    }
  }
  return () => {
    if (!anchor?.isConnected || ratio === 0 || ratio === 1) {
      setElementScrollRatio(scroller, ratio)
    } else {
      scroller.scrollTop += anchor.getBoundingClientRect().top - top
    }
  }
}

/** 窗口 resize 发生时旧宽度已经丢失，因此在阅读过程中记录位置。 */
export function trackReadingPosition(frame: HTMLIFrameElement, reading: () => boolean) {
  const doc = frame.contentDocument
  if (!doc || typeof ResizeObserver === 'undefined') return
  let width = frame.clientWidth
  let restore = rememberPreviewPosition(doc, true)
  const remember = () => {
    if (width && width === frame.clientWidth && reading()) restore = rememberPreviewPosition(doc, true)
  }
  const observer = new ResizeObserver(() => {
    if (!frame.isConnected || frame.contentDocument !== doc || !frame.clientWidth || !reading()) {
      width = 0
      return
    }
    const previous = width
    width = frame.clientWidth
    if (previous && width !== previous) restore?.()
    else if (!previous) remember()
  })
  observer.observe(frame)
  doc.addEventListener('scroll', remember, { passive: true })
  return () => {
    observer.disconnect()
    doc.removeEventListener('scroll', remember)
  }
}
