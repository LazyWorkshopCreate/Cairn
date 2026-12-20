import { enhancePreviewDocument, type PreviewContentPayload } from './documentEnhancer'
import { renderMathInDocument } from './mathRenderer'
import { renderMermaidInDocument } from './mermaidRenderer'

export interface PreviewEnhancementOptions {
  isMarkdown: boolean
  onOpenContent?: (payload: PreviewContentPayload) => void
}

/**
 * 统一在同源预览 iframe 加载完成后安装交互增强并按文档类型渲染图表与数学公式。
 * 必须先挂 `enhancePreviewDocument` 再跑 Mermaid，让观察器捕获 `pre.mermaid -> svg` 替换。
 */
export async function applyPreviewEnhancements(
  frame: HTMLIFrameElement,
  options: PreviewEnhancementOptions
): Promise<void> {
  enhancePreviewDocument(frame, { onOpenContent: options.onOpenContent })
  if (!options.isMarkdown) return
  const doc = frame.contentDocument
  await renderMermaidInDocument(doc)
  await renderMathInDocument(doc)
}
