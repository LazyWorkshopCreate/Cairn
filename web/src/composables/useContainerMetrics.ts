import { nextTick, onBeforeUnmount, onMounted, ref, watch, type Ref } from 'vue'

export interface ContainerWidthOptions {
  threshold: number
  hysteresis?: number
}

/**
 * 监听元素实际内容区宽度（ResizeObserver + window resize + 字体就绪），
 * 使用滞后阈值避免临界宽度反复切换抖动。
 */
export function useContainerWidth(
  target: Ref<HTMLElement | null | undefined>,
  options: ContainerWidthOptions,
) {
  const width = ref(0)
  const isNarrow = ref(false)
  const hysteresis = options.hysteresis ?? 12

  let observer: ResizeObserver | null = null
  let rafId = 0

  function measure() {
    const el = target.value
    if (!el) return
    const nextWidth = Math.round(el.clientWidth)
    width.value = nextWidth
    if (nextWidth <= 0) return
    if (isNarrow.value) {
      if (nextWidth >= options.threshold + hysteresis) {
        isNarrow.value = false
      }
    } else if (nextWidth < options.threshold) {
      isNarrow.value = true
    }
  }

  function scheduleMeasure() {
    if (typeof window === 'undefined') return
    if (rafId) window.cancelAnimationFrame(rafId)
    rafId = window.requestAnimationFrame(() => {
      rafId = 0
      measure()
    })
  }

  function bindElement(el: HTMLElement | null | undefined) {
    observer?.disconnect()
    observer = null
    if (!el) return
    measure()
    if (typeof ResizeObserver !== 'undefined') {
      observer = new ResizeObserver(() => measure())
      observer.observe(el)
    }
  }

  watch(target, el => {
    bindElement(el)
  })

  onMounted(() => {
    bindElement(target.value)
    window.addEventListener('resize', scheduleMeasure, { passive: true })
    void document.fonts?.ready?.then(() => {
      measure()
    })
  })

  onBeforeUnmount(() => {
    observer?.disconnect()
    observer = null
    if (rafId && typeof window !== 'undefined') window.cancelAnimationFrame(rafId)
    rafId = 0
    if (typeof window !== 'undefined') {
      window.removeEventListener('resize', scheduleMeasure)
    }
  })

  return { width, isNarrow, measure }
}

export interface HorizontalOverflowOptions {
  tolerance?: number
}

/**
 * 监听横向滚动容器是否溢出（scrollWidth > clientWidth + tolerance）及左右剩余可滚状态。
 * 响应容器尺寸、子元素增减、滚动和字体加载完成。
 */
export function useHorizontalOverflow(
  target: Ref<HTMLElement | null | undefined>,
  options: HorizontalOverflowOptions = {},
) {
  const tolerance = options.tolerance ?? 1
  const overflowing = ref(false)
  const canScrollLeft = ref(false)
  const canScrollRight = ref(false)

  let resizeObserver: ResizeObserver | null = null
  let mutationObserver: MutationObserver | null = null
  let boundEl: HTMLElement | null = null
  let rafId = 0

  function measure() {
    const el = target.value
    if (!el) {
      overflowing.value = false
      canScrollLeft.value = false
      canScrollRight.value = false
      return
    }
    const clientW = el.clientWidth
    const scrollW = el.scrollWidth
    if (clientW <= 0) {
      overflowing.value = false
      canScrollLeft.value = false
      canScrollRight.value = false
      return
    }
    const isOver = scrollW > clientW + tolerance
    overflowing.value = isOver
    canScrollLeft.value = isOver && el.scrollLeft > tolerance
    canScrollRight.value = isOver && el.scrollLeft + clientW < scrollW - tolerance
  }

  function scheduleMeasure() {
    if (typeof window === 'undefined') return
    if (rafId) window.cancelAnimationFrame(rafId)
    rafId = window.requestAnimationFrame(() => {
      rafId = 0
      measure()
    })
  }

  function onScroll() {
    measure()
  }

  function unbind() {
    resizeObserver?.disconnect()
    resizeObserver = null
    mutationObserver?.disconnect()
    mutationObserver = null
    if (boundEl) {
      boundEl.removeEventListener('scroll', onScroll)
      boundEl = null
    }
  }

  function bindElement(el: HTMLElement | null | undefined) {
    unbind()
    if (!el) {
      measure()
      return
    }
    boundEl = el
    el.addEventListener('scroll', onScroll, { passive: true })
    measure()
    if (typeof ResizeObserver !== 'undefined') {
      resizeObserver = new ResizeObserver(() => measure())
      resizeObserver.observe(el)
    }
    if (typeof MutationObserver !== 'undefined') {
      mutationObserver = new MutationObserver(() => {
        void nextTick().then(() => measure())
      })
      mutationObserver.observe(el, { childList: true, subtree: true, characterData: true })
    }
  }

  watch(target, el => {
    bindElement(el)
  })

  onMounted(() => {
    bindElement(target.value)
    window.addEventListener('resize', scheduleMeasure, { passive: true })
    void document.fonts?.ready?.then(() => {
      measure()
    })
  })

  onBeforeUnmount(() => {
    unbind()
    if (rafId && typeof window !== 'undefined') window.cancelAnimationFrame(rafId)
    rafId = 0
    if (typeof window !== 'undefined') {
      window.removeEventListener('resize', scheduleMeasure)
    }
  })

  return { overflowing, canScrollLeft, canScrollRight, measure }
}
