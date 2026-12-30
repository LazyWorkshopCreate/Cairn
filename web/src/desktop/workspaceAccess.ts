import { listen, type UnlistenFn } from '@tauri-apps/api/event'
import { desktopIpcAvailable } from './bridge'
import type { RevisionSynced } from './revisions'
import type { SyncStatus } from './sync'

// 保留待导出草稿时内核返回 revoked，没有草稿时直接移除已撤权的知识库。
export function workspaceAccess(status: SyncStatus | undefined, removed: boolean, offline: boolean) {
  const revoked = removed || status?.localState === 'revoked'
  const pinned = (status?.syncMode ?? 'none') !== 'none'
  const expired = pinned && !status?.offlineAvailable && !!status?.lastVerifiedAt
  let reason = ''
  if (revoked) reason = '此空间在服务端已归档或当前设备授权已撤销。'
  else if (offline && expired) reason = '离线副本已过期，请联网校验。'
  else if (offline && (!pinned || !status?.offlineAvailable)) reason = '此知识库尚未缓存到本机。'
  return { revoked, pinned, expired, reason }
}

/** 独立查看器替换工作台时也要接收定时同步事件。租约可能在断网期间自然过期。 */
export function observeDesktopSync(
  refresh: () => void,
  onError: (cause: unknown) => void,
  onRevision?: (revision: RevisionSynced) => void,
) {
  let stopped = false
  const listeners: UnlistenFn[] = []
  function subscribe<T>(name: string, callback: (payload: T) => void) {
    void listen<T>(name, event => { if (!stopped) callback(event.payload) }).then(unlisten => {
      if (stopped) unlisten()
      else listeners.push(unlisten)
    }).catch(cause => { if (!stopped) onError(cause) })
  }
  if (desktopIpcAvailable()) {
    subscribe<{ phase: string }>('sync:state', event => {
      if (event.phase === 'scheduled') refresh()
    })
    if (onRevision) subscribe('desktop:revision-synced', onRevision)
  }
  const timer = setInterval(refresh, 30_000)
  return () => {
    stopped = true
    clearInterval(timer)
    for (const unlisten of listeners) unlisten()
  }
}
