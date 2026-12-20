import { ref, watch } from 'vue'

interface ShareState {
  expiresAt?: string | null
  pausedAt?: string | null
  disabledAt?: string | null
}

export function shareStatus(link: ShareState, now = Date.now()) {
  if (link.disabledAt) return '已禁用'
  if (link.expiresAt && Date.parse(link.expiresAt) <= now) return '已过期'
  return link.pausedAt ? '已暂停' : '生效中'
}

export function canToggleShare(link: ShareState, now = Date.now()) {
  const status = shareStatus(link, now)
  return status === '已暂停' || status === '生效中'
}
export function useShareExpiry(visibleLinks: () => readonly ShareState[]) {
  const now = ref(Date.now())
  watch(visibleLinks, (links, _previous, cleanup) => {
    let timer: number | undefined
    function update() {
      now.value = Date.now()
      const upcoming = links.map(link => link.expiresAt && Date.parse(link.expiresAt))
        .filter((expiry): expiry is number => typeof expiry === 'number' && expiry > now.value)
      if (upcoming.length) {
        timer = window.setTimeout(update, Math.min(Math.min(...upcoming) - now.value, 2 ** 31 - 1))
      }
    }
    update()
    cleanup(() => window.clearTimeout(timer))
  }, { deep: true, immediate: true })
  return now
}
