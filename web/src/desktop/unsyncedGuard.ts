import { ref } from 'vue'
import { flushEditorBuffers } from './editorRecovery'
import { errorText } from './errors'
import { exportAllUnsyncedDrafts, unsyncedSummary, type UnsyncedSummary } from './session'

function isStaleSummaryError(cause: unknown): boolean {
  const msg = errorText(cause, '')
  return /summary=\d+|未同步.*确认|未同步.*变化|未同步草稿/.test(msg)
}

export function useUnsyncedGuard() {
  const open = ref(false)
  const busy = ref(false)
  const error = ref('')
  const summary = ref<UnsyncedSummary | null>(null)

  let pendingDestroy: ((confirmedVersion?: number) => Promise<void>) | null = null
  let resolveFlow: ((completed: boolean) => void) | null = null

  function closeCancelled() {
    open.value = false
    error.value = ''
    pendingDestroy = null
    resolveFlow?.(false)
    resolveFlow = null
  }

  async function refreshSummary(): Promise<UnsyncedSummary> {
    await flushEditorBuffers()
    const next = await unsyncedSummary()
    summary.value = next
    return next
  }

  async function start(destroy: (confirmedVersion?: number) => Promise<void>): Promise<boolean> {
    error.value = ''
    const current = await refreshSummary()
    if (!current.hasUnsynced) {
      try {
        await destroy(current.summaryVersion)
        return true
      } catch (cause) {
        if (isStaleSummaryError(cause)) {
          await refreshSummary()
        } else {
          throw cause
        }
      }
    }
    pendingDestroy = destroy
    open.value = true
    return new Promise<boolean>((resolve) => {
      resolveFlow = resolve
    })
  }

  async function executeConfirmed(exportFirst: boolean): Promise<void> {
    if (busy.value || !pendingDestroy || !summary.value) return
    busy.value = true
    error.value = ''
    try {
      const version = summary.value.summaryVersion
      await flushEditorBuffers()
      if (exportFirst && await exportAllUnsyncedDrafts() === 0) {
        throw new Error('草稿导出不完整，没有导出任何文件。')
      }
      await flushEditorBuffers()
      await pendingDestroy(version)
      open.value = false
      pendingDestroy = null
      resolveFlow?.(true)
      resolveFlow = null
    } catch (cause) {
      if (isStaleSummaryError(cause)) {
        try {
          await refreshSummary()
        } catch {
          // 保留原摘要报错信息。
        }
        error.value = '期间有新的未同步改动或状态变化，已刷新统计，请重新确认。'
      } else {
        error.value = errorText(cause, '操作失败，请重试。')
      }
    } finally {
      busy.value = false
    }
  }

  return {
    open,
    busy,
    error,
    summary,
    start,
    cancel: closeCancelled,
    exportAndContinue: () => executeConfirmed(true),
    discardAndContinue: () => executeConfirmed(false)
  }
}
