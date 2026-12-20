import { ApiError, raw } from '../api'
import { isDesktopShell } from '../platform'
import { downloadTaskAttachment } from '../tasks/taskAttachments'
import type { AttachmentView } from '../tasks/tasksApi'

export type SharedPreviewKind = 'image' | 'html_sandbox' | 'text' | 'media' | 'none'

export interface PreviewAttachmentItem {
  key: string
  fileName: string
  contentType: string
  sizeBytes: number
  sha256?: string | null
  previewKind: SharedPreviewKind
  previewable: boolean
  contentPath: string
  previewPath?: string | null
  metadataPath?: string | null
  standalonePath?: string | null
  groupLabel?: string | null
  download: () => Promise<void>
}

/** Matches the desktop shell IPC limit used by task attachments and exports. */
export const DESKTOP_IPC_MAX_BYTES = 12 * 1024 * 1024
export const SHARED_FETCH_CONCURRENCY = 4

const rasterImageTypes = new Set(['image/png', 'image/jpeg', 'image/gif', 'image/webp'])

export function baseContentType(contentType: string | null | undefined): string {
  return (contentType ?? '').split(';', 2)[0]!.trim().toLowerCase()
}

export function isRasterImageType(contentType: string | null | undefined): boolean {
  return rasterImageTypes.has(baseContentType(contentType))
}

export function exceedsDesktopPreviewLimit(sizeBytes: number): boolean {
  return isDesktopShell() && sizeBytes > DESKTOP_IPC_MAX_BYTES
}

export function desktopPreviewLimitMessage(fileName: string): string {
  return `「${fileName}」超过桌面端 12 MB 下载/预览上限，请在网页端或 CLI 查看。`
}

type QueueEntry = { run: () => void; signal: AbortSignal }

let activeFetches = 0
const queuedFetches: QueueEntry[] = []

function abortError(): DOMException {
  return new DOMException('Aborted', 'AbortError')
}

function drainFetchQueue() {
  while (activeFetches < SHARED_FETCH_CONCURRENCY && queuedFetches.length) {
    queuedFetches.shift()!.run()
  }
}

/** Runs `work` through a shared queue capped at four concurrent requests. */
export function withSharedFetchSlot<T>(signal: AbortSignal, work: () => Promise<T>): Promise<T> {
  if (signal.aborted) return Promise.reject(abortError())
  return new Promise<T>((resolve, reject) => {
    let entry: QueueEntry
    const start = () => {
      signal.removeEventListener('abort', onQueuedAbort)
      if (signal.aborted) {
        reject(abortError())
        drainFetchQueue()
        return
      }
      activeFetches += 1
      let settled = false
      let slotReleased = false
      const releaseSlot = () => {
        if (slotReleased) return
        slotReleased = true
        signal.removeEventListener('abort', onActiveAbort)
        activeFetches -= 1
        drainFetchQueue()
      }
      const settleResolved = (value: T) => {
        if (settled) return
        settled = true
        resolve(value)
      }
      const settleReject = (reason: unknown) => {
        if (settled) return
        settled = true
        reject(reason)
      }
      const onActiveAbort = () => {
        // Reject the caller promptly, but keep the permit until the underlying transport
        // promise settles: desktopRaw cannot actually cancel an in-flight invoke.
        settleReject(abortError())
      }
      signal.addEventListener('abort', onActiveAbort, { once: true })
      Promise.resolve()
        .then(work)
        .then(settleResolved, settleReject)
        .finally(releaseSlot)
    }
    const onQueuedAbort = () => {
      const index = queuedFetches.indexOf(entry)
      if (index >= 0) {
        queuedFetches.splice(index, 1)
        reject(abortError())
      }
    }
    entry = { run: start, signal }
    if (activeFetches < SHARED_FETCH_CONCURRENCY) {
      start()
      return
    }
    queuedFetches.push(entry)
    signal.addEventListener('abort', onQueuedAbort, { once: true })
  })
}

export function resetSharedFetchQueue() {
  queuedFetches.length = 0
  activeFetches = 0
}

/**
 * Queued fetch whose slot is held until the response body has been fully consumed. Keeping
 * `raw(...)` and `blob()`/`text()` inside one task prevents header-only responses from
 * releasing permits while bodies are still streaming.
 */
export function fetchSharedBlob(path: string, signal: AbortSignal): Promise<Blob> {
  return withSharedFetchSlot(signal, async () => {
    const response = await raw(path, { networkOnly: true, signal })
    if (!response.ok) throw await ApiError.from(response)
    return response.blob()
  })
}

export function fetchSharedText(path: string, signal: AbortSignal): Promise<string> {
  return withSharedFetchSlot(signal, async () => {
    const response = await raw(path, { networkOnly: true, signal })
    if (!response.ok) throw await ApiError.from(response)
    return response.text()
  })
}

export function isAbortError(error: unknown): boolean {
  return error instanceof DOMException && error.name === 'AbortError'
}

export function fromTaskAttachment(attachment: AttachmentView, groupLabel?: string | null): PreviewAttachmentItem {
  const projectId = encodeURIComponent(attachment.projectId)
  const attachmentId = encodeURIComponent(attachment.attachmentId)
  return {
    key: attachment.attachmentId,
    fileName: attachment.fileName,
    contentType: attachment.contentType,
    sizeBytes: attachment.sizeBytes,
    sha256: attachment.sha256,
    previewKind: attachment.previewKind,
    previewable: attachment.previewable,
    contentPath: attachment.contentPath,
    previewPath: attachment.previewPath,
    metadataPath: `/v1/projects/${projectId}/tasks/attachments/${attachmentId}`,
    standalonePath: `/tasks/${projectId}/attachments/${attachmentId}`,
    groupLabel: groupLabel ?? null,
    download: () => downloadTaskAttachment(attachment),
  }
}
