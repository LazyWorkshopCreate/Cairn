import { api, ApiError, raw } from '../api'
import { saveExport } from '../desktop/bridge'
import { isDesktopShell } from '../platform'
import { search, taskAttachmentsPath, type AttachmentView } from './tasksApi'

export const DESKTOP_IPC_MAX_BYTES = 12 * 1024 * 1024

export function desktopUploadSizeError(fileName: string, sizeBytes: number): string | null {
  if (!isDesktopShell()) return null
  if (sizeBytes <= DESKTOP_IPC_MAX_BYTES) return null
  return `「${fileName}」超过桌面端 12 MB 上传上限，请在网页端或 CLI 上传较大附件。`
}

export function desktopDownloadSizeError(fileName: string, sizeBytes: number): string | null {
  if (!isDesktopShell()) return null
  if (sizeBytes <= DESKTOP_IPC_MAX_BYTES) return null
  return `「${fileName}」超过桌面端 12 MB 下载/预览上限，请在网页端或 CLI 查看。`
}

export async function uploadStagedTaskAttachment(
  projectId: string,
  file: File,
): Promise<AttachmentView> {
  const limitErr = desktopUploadSizeError(file.name, file.size)
  if (limitErr) throw new Error(limitErr)
  const path = taskAttachmentsPath(projectId) + search({ fileName: file.name })
  const response = await raw(path, {
    method: 'POST',
    networkOnly: true,
    headers: { 'Content-Type': file.type || 'application/octet-stream' },
    body: file,
  })
  if (!response.ok) throw await ApiError.from(response)
  return (await response.json()) as AttachmentView
}

export async function deleteStagedTaskAttachment(
  projectId: string,
  attachmentId: string,
): Promise<void> {
  const path = `${taskAttachmentsPath(projectId)}/${encodeURIComponent(attachmentId)}`
  const response = await raw(path, { method: 'DELETE', networkOnly: true })
  if (!response.ok && response.status !== 404) {
    throw await ApiError.from(response)
  }
}

export function readTaskAttachment(projectId: string, attachmentId: string): Promise<AttachmentView> {
  return api<AttachmentView>(`${taskAttachmentsPath(projectId)}/${encodeURIComponent(attachmentId)}`, {
    networkOnly: true,
  })
}

export async function downloadTaskAttachment(attachment: AttachmentView): Promise<void> {
  const limitErr = desktopDownloadSizeError(attachment.fileName, attachment.sizeBytes)
  if (limitErr) throw new Error(limitErr)
  const sep = attachment.contentPath.includes('?') ? '&' : '?'
  const response = await raw(`${attachment.contentPath}${sep}download=true`, { networkOnly: true })
  if (!response.ok) throw await ApiError.from(response)
  if (isDesktopShell()) {
    const bytes = new Uint8Array(await response.arrayBuffer())
    await saveExport(attachment.fileName, bytes)
    return
  }
  const blob = await response.blob()
  const url = URL.createObjectURL(blob)
  try {
    const link = document.createElement('a')
    link.href = url
    link.download = attachment.fileName
    document.body.append(link)
    link.click()
    link.remove()
  } finally {
    window.setTimeout(() => URL.revokeObjectURL(url), 1000)
  }
}
