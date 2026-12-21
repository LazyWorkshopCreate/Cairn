import { readFileSync } from 'node:fs'
import { resolve } from 'node:path'
import { describe, expect, it, vi } from 'vitest'
import {
  PREVIEW_SANDBOX,
  collectImageReferences,
  renderPreviewHtml,
  safeImageUrl
} from './preview'

// happy-dom 会在 DOMPurify 移除脚本节点时短暂执行它；生产浏览器不会。
vi.stubGlobal('alert', vi.fn())

describe('desktop preview security boundary', () => {
  it('never grants scripts to the preview iframe', () => {
    // 与 desktop/preview.ts 的 PREVIEW_SANDBOX 保持一致（既有测试曾漏掉三个权限值）。
    expect(PREVIEW_SANDBOX).toBe(
      'allow-same-origin allow-popups allow-popups-to-escape-sandbox allow-downloads')
    expect(PREVIEW_SANDBOX).toContain('allow-same-origin')
    expect(PREVIEW_SANDBOX).not.toContain('allow-scripts')
  })

  it('strips scripts, inline handlers and javascript urls', () => {
    const html = renderPreviewHtml(
      '<script>alert(1)</script><p onclick="alert(2)">正文</p><a href="javascript:alert(3)">坏链接</a>',
      2
    )
    expect(html).not.toContain('<script')
    expect(html).not.toContain('alert(1)')
    expect(html).not.toContain('onclick')
    expect(html).not.toContain('javascript:')
    expect(html).toContain('正文')
    expect(html).toContain("script-src 'none'")
  })

  it('keeps absolute https links and rewrites relative images to the local protocol', () => {
    const html = renderPreviewHtml(
      '<a href="https://example.com/page">链接</a><img src="images/a.png" />',
      2,
      'light',
      'cairn-asset://ws/w1/n1/'
    )
    expect(html).toContain('href="https://example.com/page"')
    expect(html).toContain('rel="noopener noreferrer"')
    expect(html).toContain('cairn-asset://ws/w1/n1/images/a.png')
  })

  it('rejects unsafe relative asset references', () => {
    const base = 'cairn-asset://ws/w1/n1/'
    expect(safeImageUrl('images/a.png', base)).toBe(base + 'images/a.png')
    for (const bad of ['/etc/passwd', 'C:/x.png', 'a\\b.png', 'a.png?x', 'a.png#x', 'a%zz.png', 'a\u0001.png',
      '../x.png', 'images/../../x.png', './x.png']) {
      expect(safeImageUrl(bad, base)).toBeNull()
    }
    // %XX 是合法编码形式（文件名含空格），按解码后的路径校验。
    expect(safeImageUrl('images/b%20c.png', base)).toBe(base + 'images/b%20c.png')
  })

  it('markdown renderer disables raw html', () => {
    const html = renderPreviewHtml('# 标题\n\n<script>bad()</script>\n\n**加粗**', 1)
    // html:false 会把原始 HTML 转义成纯文本，不产生可执行的 <script> 节点。
    expect(html).not.toContain('<script')
    expect(html).toContain('&lt;script&gt;')
    expect(html).toContain('标题')
    expect(html).toContain('<strong>加粗</strong>')
  })

  it('csp allows both custom scheme and webview2 localhost form', () => {
    const custom = renderPreviewHtml('正文', 1, 'light', 'cairn-asset://localhost/')
    expect(custom).toContain('img-src cairn-asset://localhost/ http://cairn-asset.localhost/')
    const windows = renderPreviewHtml('正文', 1, 'light', 'http://cairn-asset.localhost/')
    expect(windows).toContain('img-src http://cairn-asset.localhost/ cairn-asset://localhost/')
    expect(windows).toContain('script-src \'none\'')
  })

  it('drops relative images when the workspace has no offline copy', () => {
    // 未固定离线的空间不会缓存正文，留下相对图片只会得到必然 404 的断链（§7.1）。
    const html = renderPreviewHtml(
      '<p>正文</p><img src="images/a.png" alt="示意图" />',
      2,
      'light',
      ''
    )
    expect(html).not.toContain('images/a.png')
    expect(html).toContain('alt="示意图"')
    expect(html).toContain("img-src data:")
  })

  it('collects relative image references from markdown and html', () => {
    const markdown = collectImageReferences(
      '# 标题\n\n![图一](images/a.png)\n\n![图二](<images/b c.png> "标题")\n\n' +
        '![再次](images/a.png)\n\n![远程](https://example.com/x.png)',
      1
    )
    // 重复引用只取一次；绝对 URL 不进入内联流程。
    expect(markdown).toEqual(['images/a.png', 'images/b c.png'])
    const html = collectImageReferences(
      '<p><img src="images/a.png"><img data-src="images/skip.png" src="images/b.png"></p>',
      2
    )
    expect(html).toEqual(['images/a.png', 'images/b.png'])
    for (const bad of ['/etc/passwd', 'a%zz.png', 'javascript:alert(1)', 'images//a.png']) {
      expect(collectImageReferences(`![x](${bad})`, 1)).toEqual([])
    }
    // 同级目录引用（`../images/a.png`）合法：由调用方相对文档目录规范化后取图。
    expect(collectImageReferences('![图](../images/a.png)', 1)).toEqual(['../images/a.png'])
    expect(collectImageReferences('<img src="../images/b.png">', 2)).toEqual(['../images/b.png'])
  })

  it('prefers inlined data urls over the local protocol', () => {
    // 内联图来自已认证通道，在线（无本地副本）与离线都能显示（§9.2）。
    const inline = 'data:image/png;base64,iVBORw0KGgo='
    const online = renderPreviewHtml(
      '<img src="images/a.png" alt="图" />', 2, 'light', '', { 'images/a.png': inline })
    expect(online).toContain(`src="${inline}"`)
    const cached = renderPreviewHtml(
      '<img src="images/a.png" />', 2, 'light', 'cairn-asset://localhost/ws/w1/n1/',
      { 'images/a.png': inline })
    expect(cached).toContain(`src="${inline}"`)
    expect(cached).not.toContain('cairn-asset://localhost/ws/w1/n1/images/a.png')
    // 渲染结果里的 src 已被 markdown-it 编码，仍要命中解码后路径的键。
    const encoded = renderPreviewHtml(
      '![图](<images/b c.png>)', 1, 'light', '', { 'images/b c.png': inline })
    expect(encoded).toContain(`src="${inline}"`)
    // 同级目录引用可内联，但不会退化成必然 404 的本地协议地址（协议侧拒绝 `..`）。
    const sibling = renderPreviewHtml(
      '![图](../images/a.png)', 1, 'light', 'cairn-asset://localhost/ws/w1/n1/',
      { '../images/a.png': inline })
    expect(sibling).toContain(`src="${inline}"`)
    const withoutInline = renderPreviewHtml(
      '![图](../images/a.png)', 1, 'light', 'cairn-asset://localhost/ws/w1/n1/')
    expect(withoutInline).not.toContain('../images/a.png')
  })

  it('uses strict style-src self csp and avoids regex html corruption', () => {
    const html = renderPreviewHtml(
      '<p title="1 > 0" onclick="alert(1)">正文</p><a href="https://example.com" title="a > b" rel="opener" target="_self">外链</a>',
      2,
      'light',
      'cairn-asset://localhost/'
    )
    expect(html).toContain("style-src 'self'")
    expect(html).not.toContain("'unsafe-inline'")
    expect(html).not.toContain('onclick')
    expect(html).not.toContain('rel="opener"')
    expect(html).toContain('rel="noopener noreferrer"')
    expect(html).not.toContain('_self')
    const parsed = new DOMParser().parseFromString(html, 'text/html')
    expect(parsed.querySelector('p')?.getAttribute('title')).toBe('1 > 0')
    expect(parsed.querySelector('a')?.getAttribute('title')).toBe('a > b')
    expect(parsed.querySelector('a')?.getAttribute('href')).toBe('https://example.com')
    expect(parsed.querySelector('a')?.getAttribute('rel')).toBe('noopener noreferrer')
    expect(parsed.querySelector('a')?.getAttribute('target')).toBe('_blank')
    expect(html).toContain("font-src 'self'")
    expect(html).toContain('/katex.min.css')
  })

  it('parses markdown inline and block math while preserving currency text, inline code, and subscripts', () => {
    const md = [
      '价格从 $50 到 $100 不算公式，行内代码 `$not_math$` 不算公式，行内公式 $S_{\\text{mem}}(a \\mid x) + a_i + b_j$ 与 $\\Delta V < 0$ 应渲染。',
      '',
      '$$',
      'S_{\\text{mem}}(a \\mid x) = \\sum_{k \\in M^+(x,a)} \\omega_k \\times \\mathrm{LCB}_{90}(\\Delta V_k)',
      '$$',
      '',
      '```text',
      '$not_math$',
      '```'
    ].join('\n')
    const html = renderPreviewHtml(md, 1)
    const parsed = new DOMParser().parseFromString(html, 'text/html')
    const inlineMaths = parsed.querySelectorAll('span.math')
    const blockMaths = parsed.querySelectorAll('div.math')

    expect(inlineMaths).toHaveLength(2)
    expect(inlineMaths[0]?.textContent).toBe('\\(S_{\\text{mem}}(a \\mid x) + a_i + b_j\\)')
    expect(inlineMaths[1]?.textContent).toBe('\\(\\Delta V < 0\\)')
    expect(blockMaths).toHaveLength(1)
    expect(blockMaths[0]?.textContent).toContain('S_{\\text{mem}}(a \\mid x)')
    expect(parsed.querySelector('p code')?.textContent).toBe('$not_math$')
    expect(parsed.querySelector('pre code')?.textContent).toContain('$not_math$')
    expect(parsed.body.textContent).toContain('$50 到 $100')
  })

  it('aligns local desktop preview typography to 16px via external CSS without relaxing style-src CSP', () => {
    const lightHtml = renderPreviewHtml('# 标题\n\n正文', 1, 'light')
    expect(lightHtml).toContain('<html lang="zh-CN" class="theme-light">')
    expect(lightHtml).toContain('<link rel="stylesheet" href="/desktop-preview.css" />')
    const preview = new DOMParser().parseFromString(lightHtml, 'text/html')
    const helpers = preview.querySelector('link#preview-enhance-style[rel=stylesheet]')
    expect(helpers?.getAttribute('href')).toMatch(/^\/[^/].*\.css/)
    expect(preview.querySelector('style, script')).toBeNull()
    expect(lightHtml).toContain('<body><article class="knowledge-preview markdown-body">')
    expect(lightHtml).toContain("style-src 'self'")
    expect(lightHtml).not.toContain("'unsafe-inline'")

    const darkHtml = renderPreviewHtml('# 标题\n\n正文', 1, 'dark')
    expect(darkHtml).toContain('<html lang="zh-CN" class="theme-dark">')
    expect(darkHtml).toContain('<link rel="stylesheet" href="/markdown-theme-dark.css" />')

    const desktopCss = readFileSync(resolve(__dirname, '../../public/desktop-preview.css'), 'utf8')
    expect(desktopCss).toContain('.markdown-body')
    expect(desktopCss).toContain('font-size: 16px;')
    expect(renderPreviewHtml('# 宽屏', 1, 'light', '', {}, true)).toContain('class="theme-light preview-wide"')
  })

  it('supports attribute-less br tags in markdown tables while escaping raw html and attributes', () => {
    const md = [
      '| 项 | 值 |',
      '| --- | --- |',
      '| 换行 | 第一行<br>第二行<br/>第三行<br />第四行 |',
      '| 安全 | <br onclick="alert(1)"> `<br>` <node-name> |',
    ].join('\n')
    const html = renderPreviewHtml(md, 1)
    const parsed = new DOMParser().parseFromString(html, 'text/html')
    const cells = parsed.querySelectorAll('tbody td')

    expect(cells[1]?.querySelectorAll('br')).toHaveLength(3)
    expect(cells[1]?.textContent?.replace(/\s+/g, ' ').trim()).toBe('第一行 第二行 第三行 第四行')
    expect(cells[3]?.querySelectorAll('br')).toHaveLength(0)
    expect(cells[3]?.querySelector('code')?.textContent).toBe('<br>')
    expect(cells[3]?.textContent).toContain('<br onclick="alert(1)">')
    expect(cells[3]?.textContent).toContain('<node-name>')
  })
})
