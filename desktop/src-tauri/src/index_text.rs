/// 本地全文索引的文本提取（§6.4）。语义对齐服务端 `IndexTextExtractor`：
/// Markdown 去语法、HTML 去 script/style/noscript/template/svg 与标签、
/// 空白折叠、截断 20k 字符。图片没有正文。
pub const MAX_BODY_CHARS: usize = 20_000;

pub fn extract_body(bytes: &[u8], kind: i64, content_type: &str) -> String {
    let text = String::from_utf8_lossy(bytes);
    let cleaned = match kind {
        1 => strip_markdown(&text),
        2 => strip_html(&text),
        _ if content_type.starts_with("text/") => strip_markdown(&text),
        _ => String::new(),
    };
    let collapsed = collapse_whitespace(&cleaned);
    collapsed.chars().take(MAX_BODY_CHARS).collect()
}

fn strip_markdown(input: &str) -> String {
    let mut output = String::with_capacity(input.len());
    let mut in_fence = false;
    for line in input.lines() {
        let trimmed = line.trim_start();
        if trimmed.starts_with("```") || trimmed.starts_with("~~~") {
            in_fence = !in_fence;
            output.push(' ');
            continue;
        }
        if in_fence {
            output.push(' ');
            continue;
        }
        let mut line_output = String::with_capacity(line.len());
        let mut chars = line.chars().peekable();
        let mut in_inline_code = false;
        while let Some(character) = chars.next() {
            match character {
                '`' => {
                    in_inline_code = !in_inline_code;
                    line_output.push(' ');
                }
                '#' | '*' | '_' | '>' | '~' | '|' | '[' | '(' | ')' | '!' | '-' | '+' => {
                    line_output.push(' ');
                }
                ']' => {
                    // `[文本](URL)`：URL 属于链接语法，不进入全文索引。
                    line_output.push(' ');
                    if chars.peek() == Some(&'(') {
                        chars.next();
                        for next in chars.by_ref() {
                            if next == ')' {
                                break;
                            }
                        }
                    }
                }
                '\\' => {
                    if let Some(next) = chars.next() {
                        line_output.push(next);
                    }
                }
                '<' => {
                    // 去掉 HTML 标签，但保留标签之间的文本。
                    let mut tag = String::new();
                    let mut closed = false;
                    for next in chars.by_ref() {
                        if next == '>' {
                            closed = true;
                            break;
                        }
                        tag.push(next);
                    }
                    if !closed {
                        line_output.push_str(&tag);
                    }
                    line_output.push(' ');
                }
                _ => line_output.push(character),
            }
        }
        output.push_str(&line_output);
        output.push(' ');
    }
    output
}

fn strip_html(input: &str) -> String {
    let lower = input.to_ascii_lowercase();
    let mut masked = input.as_bytes().to_vec();
    // 先把 script/style/noscript/template/svg 整块用空格屏蔽（按字节替换，
    // 起止都落在 ASCII 标签上，不会切断多字节字符）。
    for name in ["script", "style", "noscript", "template", "svg"] {
        let open = format!("<{name}");
        let close = format!("</{name}>");
        let mut position = 0usize;
        while position < lower.len() {
            let Some(offset) = lower[position..].find(&open) else {
                break;
            };
            let start = position + offset;
            let tag_end = lower[start..]
                .find('>')
                .map(|value| start + value + 1)
                .unwrap_or(lower.len());
            let end = lower[tag_end..]
                .find(&close)
                .map(|value| tag_end + value + close.len())
                .unwrap_or(lower.len());
            let safe_end = end.min(masked.len());
            if safe_end > start {
                for byte in &mut masked[start..safe_end] {
                    *byte = b' ';
                }
            }
            position = end.max(tag_end);
        }
    }
    // 再去掉剩余标签，保留标签之间的文本。
    let cleaned = String::from_utf8_lossy(&masked);
    let mut output = String::with_capacity(cleaned.len());
    let mut in_tag = false;
    for character in cleaned.chars() {
        match character {
            '<' => {
                in_tag = true;
                output.push(' ');
            }
            '>' => in_tag = false,
            _ if !in_tag => output.push(character),
            _ => {}
        }
    }
    decode_entities(&output)
}

fn decode_entities(input: &str) -> String {
    input
        .replace("&nbsp;", " ")
        .replace("&amp;", "&")
        .replace("&lt;", "<")
        .replace("&gt;", ">")
        .replace("&quot;", "\"")
        .replace("&#39;", "'")
}

fn collapse_whitespace(input: &str) -> String {
    let mut output = String::with_capacity(input.len());
    let mut pending_space = false;
    for character in input.chars() {
        if character.is_whitespace() {
            pending_space = true;
        } else {
            if pending_space && !output.is_empty() {
                output.push(' ');
            }
            pending_space = false;
            output.push(character);
        }
    }
    output
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn markdown_syntax_is_removed() {
        let body = extract_body(
            "# 标题\n\n**正文** `code` [链接](https://a)".as_bytes(),
            1,
            "text/markdown",
        );
        assert!(body.contains("标题"));
        assert!(body.contains("正文"));
        assert!(!body.contains("**"));
        assert!(!body.contains("`code`"));
        assert!(!body.contains("https://a"));
    }

    #[test]
    fn html_script_and_style_are_removed() {
        let body = extract_body(
            "<html><head><style>p{color:red}</style></head><body><h1>标题</h1><script>alert(1)</script><p>正文&nbsp;内容</p></body></html>".as_bytes(),
            2,
            "text/html",
        );
        assert!(body.contains("标题"));
        assert!(body.contains("正文 内容"));
        assert!(!body.contains("alert"));
        assert!(!body.contains("color:red"));
        assert!(!body.contains("<script>"));
    }

    #[test]
    fn images_have_no_body_and_text_is_truncated() {
        assert!(extract_body(b"\x89PNG", 3, "image/png").is_empty());
        let long = "# 啊".repeat(30_000);
        assert!(
            extract_body(long.as_bytes(), 1, "text/markdown")
                .chars()
                .count()
                <= MAX_BODY_CHARS
        );
    }
}
