export interface PreviewImageLoadOptions {
  references: string[]
  /** Maps a document-relative reference to a workspace path; null means "not resolvable". */
  resolvePath: (reference: string) => string | null
  /** Reads one preview image; returns null on failure or when the image is too large. */
  load: (path: string) => Promise<Blob | null>
  /** True while the captured preview generation is still the active one. */
  isCurrent: () => boolean
  blobToDataUrl: (blob: Blob) => Promise<string>
  concurrency?: number
  limit?: number
}

/**
 * Loads inline preview images for the current document. Returns `null` when the generation was
 * superseded at any point (including after the last image finished), so a stale completed result
 * can never replace the map of the document that replaced it. The desktop `raw` transport has no
 * physical IPC cancellation, so the generation must be re-checked after every await, not only via
 * `AbortSignal` (SOL-R2-04).
 */
export async function collectPreviewImageMap(
  options: PreviewImageLoadOptions,
): Promise<Record<string, string> | null> {
  const { references, resolvePath, load, isCurrent, blobToDataUrl } = options
  const limit = options.limit ?? 12
  const concurrency = Math.max(1, options.concurrency ?? 4)
  if (!isCurrent()) return null
  if (!references.length) return {}

  const map: Record<string, string> = {}
  let cursor = 0
  const runners = Array.from({ length: Math.min(concurrency, limit, references.length) }, async () => {
    while (cursor < Math.min(references.length, limit)) {
      const reference = references[cursor++]
      if (reference === undefined) return
      if (!isCurrent()) return
      const path = resolvePath(reference)
      if (!path) continue
      let blob: Blob | null = null
      try {
        blob = await load(path)
      } catch {
        continue
      }
      if (!isCurrent()) return
      if (!blob || blob.size > 2 * 1024 * 1024) continue
      let dataUrl: string
      try {
        dataUrl = await blobToDataUrl(blob)
      } catch {
        continue
      }
      // Re-check after the last async step: a result that completed after the document switched
      // must be dropped, not merged into the new document's map.
      if (!isCurrent()) return
      map[reference] = dataUrl
    }
  })
  await Promise.all(runners)
  if (!isCurrent()) return null
  return map
}
