import { onBeforeUnmount, ref, watch } from 'vue'

/**
 * 判断页面当前是否存在可见的 Element Plus 确认框，避免内嵌视图或全屏的 Esc 捕获抢先吞掉确认框关闭键。
 */
export function hasVisibleMessageBox(): boolean {
  if (typeof document === 'undefined') return false
  const candidates = document.querySelectorAll<HTMLElement>('.el-overlay.is-message-box, .app-confirm-dialog')
  for (const el of candidates) {
    let cur: HTMLElement | null = el
    let visible = true
    while (cur) {
      if (
        cur.hasAttribute('hidden')
        || cur.getAttribute('aria-hidden') === 'true'
        || cur.style.display === 'none'
        || cur.style.visibility === 'hidden'
      ) {
        visible = false
        break
      }
      cur = cur.parentElement
    }
    if (visible) return true
  }
  return false
}

/**
 * 复用全屏查看状态与 Capture 阶段 Escape 退出：
 * 仅在全屏开启且无确认框可见时拦截 Esc 并阻止同层及外层监听，避免连带关闭外层抽屉或对话框。
 */
export function useFullscreen(options: { canEscape?: () => boolean } = {}) {
  const isFullscreen = ref(false)

  function onDocumentKeydown(event: KeyboardEvent): void {
    if (event.key !== 'Escape' || !isFullscreen.value) return
    if (hasVisibleMessageBox()) return
    if (options.canEscape && !options.canEscape()) return
    event.preventDefault()
    event.stopPropagation()
    event.stopImmediatePropagation()
    isFullscreen.value = false
  }

  watch(isFullscreen, active => {
    if (typeof document === 'undefined') return
    if (active) document.addEventListener('keydown', onDocumentKeydown, true)
    else document.removeEventListener('keydown', onDocumentKeydown, true)
  })

  onBeforeUnmount(() => {
    if (typeof document !== 'undefined') {
      document.removeEventListener('keydown', onDocumentKeydown, true)
    }
  })

  function toggleFullscreen(): void {
    isFullscreen.value = !isFullscreen.value
  }

  function exitFullscreen(): void {
    isFullscreen.value = false
  }

  return { isFullscreen, toggleFullscreen, exitFullscreen }
}
