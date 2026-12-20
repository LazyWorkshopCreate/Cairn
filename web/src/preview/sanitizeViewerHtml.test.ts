import { describe, expect, it } from 'vitest'
import { buildDomPurifyConfig } from './domSanitize'
import { buildViewerDiagramSrcdoc, safeViewerMediaUrl, sanitizeViewerHtml } from './sanitizeViewerHtml'

describe('PreviewContentViewer sanitizer boundary', () => {
  it('strips scripts, handlers and unsafe links from table html while preserving https links', () => {
    const clean = sanitizeViewerHtml(
      '<table><tbody><tr><td onclick="alert(1)">ok</td><td>' +
        '<a href="javascript:alert(2)">bad</a>' +
        '<a href="https://example.com" target="_self" rel="opener">good</a>' +
        '<img src="x" onerror="alert(3)" /><script>alert(4)</script>' +
        '</td></tr></tbody></table>',
      'table'
    )
    expect(clean).toContain('<table>')
    expect(clean).toContain('ok')
    expect(clean).not.toContain('<script')
    expect(clean).not.toContain('onclick')
    expect(clean).not.toContain('onerror')
    expect(clean).not.toContain('javascript:')
    expect(clean).not.toContain('<img')
    expect(clean).toContain('href="https://example.com"')
    expect(clean).toContain('rel="noopener noreferrer"')
    expect(clean).toContain('target="_blank"')
  })

  it('sanitizes mermaid diagram svg while stripping host style tags and unsafe links', () => {
    const clean = sanitizeViewerHtml(
      '<svg id="knowledge-diagram-1" viewBox="0 0 100 100" onload="alert(1)">' +
        '<style>@import url(https://evil.test/x.css); .node rect{fill:#fff} path{marker-end:url(#arrow)}</style>' +
        '<script>alert(2)</script>' +
        '<g><rect width="10" height="10" /><foreignObject width="50" height="20">' +
        '<div><span>标题</span><img src="x" onerror="alert(3)" /></div></foreignObject></g>' +
        '<a href="javascript:alert(4)"><text>bad</text></a>' +
        '</svg>',
      'diagram'
    )
    expect(clean).toContain('<svg')
    expect(clean).toContain('标题')
    expect(clean).not.toContain('<style')
    expect(clean).not.toContain('.node rect')
    expect(clean).not.toContain('@import')
    expect(clean).not.toContain('onload')
    expect(clean).not.toContain('<script')
    expect(clean).not.toContain('<img')
    expect(clean).not.toContain('onerror')
    expect(clean).not.toContain('evil.test')
    expect(clean).not.toContain('javascript:')
  })

  it('enables foreignobject HTML integration point in DOMPurify SVG config and blocks mXSS nesting inside foreignObject', () => {
    const config = buildDomPurifyConfig({
      allowedTags: new Set(['svg', 'foreignobject', 'div', 'span', 'p']),
      allowedAttributes: new Set(['xmlns', 'viewbox', 'style', 'class']),
      forbidTags: ['script', 'img', 'style'],
      allowAria: true,
      useSvgProfile: true
    }) as Record<string, unknown>

    expect(config.HTML_INTEGRATION_POINTS).toEqual({ foreignobject: true })
    expect(config.FORBID_TAGS).toContain('style')

    // Smuggled <style>, nested <svg>, and nested <foreignObject> inside <foreignObject> must be stripped,
    // while legitimate Mermaid <foreignObject><div><span><p> labels survive.
    const clean = sanitizeViewerHtml(
      '<svg id="knowledge-diagram-2" viewBox="0 0 800 320">' +
        '<style>#knowledge-diagram-2 .node rect{fill:#eee}</style>' +
        '<g class="node"><rect width="180" height="54" />' +
        '<foreignObject width="160" height="44">' +
        '<div xmlns="http://www.w3.org/1999/xhtml"><span class="nodeLabel"><p>LocalIndexService (DataProtection)</p></span>' +
        '<style>body{display:none}</style><svg><rect width="1" height="1"/></svg><foreignObject><div>nested</div></foreignObject>' +
        '</div></foreignObject></g></svg>',
      'diagram'
    )
    expect(clean).toContain('LocalIndexService (DataProtection)')
    expect(clean).not.toContain('<style')
    expect(clean).not.toContain('#knowledge-diagram-2 .node rect')
    expect(clean).not.toContain('body{display:none}')
    expect(clean).not.toContain('nested')
  })

  it('strips svg style elements and blocks css escape / image-set / expression inline style bypasses', () => {
    const clean = sanitizeViewerHtml(
      '<svg viewBox="0 0 10 10">' +
        '<style>rect{fill:url(https://evil.test/p.svg#x)}</style>' +
        '<rect width="10" height="10" style="fill:u\\72 l(https://evil.test/a.svg)" />' +
        '<rect width="10" height="10" style="background-image:image-set(url(https://evil.test/b.png) 1x)" />' +
        '<rect width="10" height="10" style="width:expression(alert(1))" />' +
        '<rect width="10" height="10" style="fill:url(#safeGradient)" />' +
        '<rect width="10" height="10" style="fill:#00aa88" />' +
        '</svg>',
      'diagram'
    )
    expect(clean).not.toContain('<style')
    expect(clean).not.toContain('evil.test')
    expect(clean).not.toContain('u\\72')
    expect(clean).not.toContain('image-set')
    expect(clean).not.toContain('expression')
    expect(clean).toContain('url(#safeGradient)')
    expect(clean).toContain('fill:#00aa88')
  })

  it('builds a zero-egress sandboxed srcdoc that keeps sanitized Mermaid styles inside the isolated document', () => {
    const srcdoc = buildViewerDiagramSrcdoc(
      '<svg id="knowledge-diagram-3" viewBox="0 0 400 200" onload="alert(1)">' +
        '<style>#knowledge-diagram-3 .node rect{fill:#ececff;stroke:#9370db;stroke-width:1px}' +
        '#knowledge-diagram-3 .edgeLabel{background-color:#e8e8e8}' +
        '#knowledge-diagram-3 .arrow{marker-end:url(#arrow)}</style>' +
        '<style>@import url(https://evil.test/theme.css); .node{fill:url(https://evil.test/x.svg#y)}</style>' +
        '<script>alert(2)</script>' +
        '<defs><marker id="arrow"><path d="M0 0L10 5L0 10z" /></marker></defs>' +
        '<g class="node"><rect width="120" height="48" /><text>节点 A</text></g>' +
        '<a href="javascript:alert(3)"><text>bad</text></a>' +
        '</svg>'
    )
    expect(srcdoc.startsWith('<!doctype html>')).toBe(true)
    expect(srcdoc).toContain("default-src 'none'")
    expect(srcdoc).toContain("style-src 'unsafe-inline'")
    expect(srcdoc).toContain("connect-src 'none'")
    // 合法的图内样式表保留在 srcdoc 里，Mermaid 主题/描边/箭头仍可渲染。
    expect(srcdoc).toContain('#knowledge-diagram-3 .node rect{fill:#ececff;stroke:#9370db')
    expect(srcdoc).toContain('marker-end:url(#arrow)')
    expect(srcdoc).toContain('节点 A')
    // 危险构造、脚本与链接整段丢弃。
    expect(srcdoc).not.toContain('@import')
    expect(srcdoc).not.toContain('evil.test')
    expect(srcdoc).not.toContain('<script')
    expect(srcdoc).not.toContain('javascript:')
    expect(srcdoc).not.toContain('onload')
  })

  it('returns an empty srcdoc for empty diagram payloads', () => {
    expect(buildViewerDiagramSrcdoc('')).toBe('')
    expect(buildViewerDiagramSrcdoc('<div>not a diagram</div>')).toBe('')
  })

  it('allows only safe image urls in fullscreen media viewer', () => {
    expect(safeViewerMediaUrl('cairn-asset://localhost/ws/w1/node/n1')).toBe(
      'cairn-asset://localhost/ws/w1/node/n1'
    )
    expect(safeViewerMediaUrl('http://cairn-asset.localhost/ws/w1/node/n1')).toBe(
      'http://cairn-asset.localhost/ws/w1/node/n1'
    )
    expect(safeViewerMediaUrl('/v1/workspaces/1/files/a.png')).toBe('/v1/workspaces/1/files/a.png')
    expect(safeViewerMediaUrl('/share/abc123def456/assets/00000000-0000-0000-0000-000000000001?token=tok')).toBe(
      '/share/abc123def456/assets/00000000-0000-0000-0000-000000000001?token=tok'
    )
    expect(safeViewerMediaUrl('//evil.test/x.png')).toBe('')
    expect(safeViewerMediaUrl('https://cdn.example.com/a.png')).toBe('https://cdn.example.com/a.png')
    expect(safeViewerMediaUrl('data:image/png;base64,iVBORw0KGgo=')).toBe('data:image/png;base64,iVBORw0KGgo=')
    expect(safeViewerMediaUrl('javascript:alert(1)')).toBe('')
    expect(safeViewerMediaUrl('data:text/html,<script>alert(1)</script>')).toBe('')
    expect(safeViewerMediaUrl('http://evil.test/x.png')).toBe('')
  })
})
