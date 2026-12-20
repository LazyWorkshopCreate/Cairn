import { assetOrigin } from '../platform'
import { desktopRaw, saveExport } from './bridge'

export function desktopMediaUrl(workspaceId: string, nodeId: string, etag: string,
  previewOnly: boolean, revisionId?: string): string {
  const root = `${assetOrigin()}media/${encodeURIComponent(workspaceId)}`
  if (previewOnly) {
    return `${root}/preview/${encodeURIComponent(nodeId)}` +
      (revisionId ? `?revisionId=${encodeURIComponent(revisionId)}` : '')
  }
  if (revisionId) return `${root}/revision/${encodeURIComponent(revisionId)}`
  return `${root}/current/${encodeURIComponent(nodeId)}?tag=${encodeURIComponent(etag)}`
}

export async function downloadDesktopAsset(url: string, name: string) {
  const meta = await desktopRaw(url, { method: 'HEAD' })
  if (!meta.ok) throw new Error(`下载失败（${meta.status}）。`)
  const size = Number(meta.headers.get('content-length') ?? 0)
  const chunkSize = 8 * 1024 * 1024
  if (size <= chunkSize) {
    const response = await desktopRaw(url)
    if (!response.ok) throw new Error(`下载失败（${response.status}）。`)
    return saveExport(name, new Uint8Array(await response.arrayBuffer()))
  }
  if (size > 100 * 1024 * 1024) throw new Error('文件超过 100 MB 下载上限。')
  const output = new Uint8Array(size)
  const etag = meta.headers.get('etag')
  for (let start = 0; start < size; start += chunkSize) {
    const end = Math.min(start + chunkSize, size) - 1
    const headers: Record<string, string> = { Range: `bytes=${start}-${end}` }
    if (etag) headers['If-Match'] = etag
    const response = await desktopRaw(url, { headers })
    if (response.status !== 206 || response.headers.get('content-range') !== `bytes ${start}-${end}/${size}` ||
        (etag && response.headers.get('etag') !== etag)) throw new Error('下载范围或文件版本已变化，请重试。')
    const bytes = new Uint8Array(await response.arrayBuffer())
    if (bytes.length !== end - start + 1) throw new Error('下载不完整，请重试。')
    output.set(bytes, start)
  }
  await saveExport(name, output)
}
