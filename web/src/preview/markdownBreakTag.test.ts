import MarkdownIt from 'markdown-it'
import { describe, expect, it } from 'vitest'
import { markdownMathPlugin } from '../desktop/markdownMath'
import { markdownBreakTagPlugin } from './markdownBreakTag'

describe('markdownBreakTagPlugin', () => {
  const md = new MarkdownIt({ html: false, linkify: false, breaks: false })
    .use(markdownMathPlugin)
    .use(markdownBreakTagPlugin)

  it('converts attribute-less br tags in tables and formatted text into hard breaks', () => {
    const html = md.render([
      '| 场景 | 内容 |',
      '| --- | --- |',
      '| 多行 | 第一行<br>第二行<br/>第三行<br />第四行<BR>第五行<br >第六行 |',
      '| 组合 | **加粗<br>文本** [链接<br>文本](https://example.com) |',
    ].join('\n'))

    const row = html.match(/<tbody>([\s\S]*)<\/tbody>/)?.[1] ?? ''
    const brCount = row.match(/<br>/g)?.length ?? 0
    expect(brCount).toBe(7)
    expect(html).toContain('<strong>加粗<br>\n文本</strong>')
    expect(html).toContain('<a href="https://example.com">链接<br>\n文本</a>')
  })

  it('keeps inline code, fenced code, escaped tags, math, attribute-bearing br, and raw html escaped', () => {
    const html = md.render([
      '| 边界 | 输入 |',
      '| --- | --- |',
      '| 代码与公式 | `<br>` \\<br> $a<br>b$ |',
      '| 非法与普通HTML | <br onclick="alert(1)"> <br style="color:red"> </br> <br/ > <branch> <script>bad()</script> <node-name> |',
      '',
      '```md',
      '| a<br>b |',
      '```',
    ].join('\n'))

    expect(html).toContain('<code>&lt;br&gt;</code>')
    expect(html).toContain('&lt;br&gt;')
    expect(html).toContain('<span class="math">\\(a&lt;br&gt;b\\)</span>')
    expect(html).toContain('&lt;br onclick=&quot;alert(1)&quot;&gt;')
    expect(html).toContain('&lt;br style=&quot;color:red&quot;&gt;')
    expect(html).toContain('&lt;/br&gt;')
    expect(html).toContain('&lt;br/ &gt;')
    expect(html).toContain('&lt;branch&gt;')
    expect(html).toContain('&lt;script&gt;bad()&lt;/script&gt;')
    expect(html).toContain('&lt;node-name&gt;')
    expect(html).not.toMatch(/<br\s+onclick/i)
    expect(html).not.toContain('<script>')
    expect(html).not.toContain('<branch>')
    expect(html).toContain('<pre><code class="language-md">| a&lt;br&gt;b |\n</code></pre>')
  })

})
