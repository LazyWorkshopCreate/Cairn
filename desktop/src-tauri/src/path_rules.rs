use crate::error::{AppError, Result};
use unicode_normalization::UnicodeNormalization;

/// 镜像 `src/Cairn.Server/Files/FilePath.cs` 的 `ValidName`。
/// 长度按 UTF-16 code unit 计（与 .NET `string.Length` 一致）。
pub fn valid_name(name: &str) -> bool {
    !name.trim().is_empty()
        && name.encode_utf16().count() <= 200
        && name != "."
        && name != ".."
        && name == name.trim()
        && !name.ends_with('.')
        && !name.chars().any(|c| {
            matches!(c, '<' | '>' | ':' | '"' | '|' | '?' | '*' | '\\' | '/') || c.is_control()
        })
}

/// 镜像 `FilePath.Normalize`：`FormC` + `ToUpperInvariant`。
/// .NET 的不变大写是**单字符简单映射**，而 Rust `char::to_uppercase()` 对
/// `ß` 等字符会展开成多字符（"SS"）；这里保留原字符以对齐服务端，
/// 否则本地判定「不重名」而服务端返回 409（§6.2、附录修订 15）。
pub fn normalize_name(name: &str) -> String {
    let composed: String = name.nfc().collect();
    composed
        .chars()
        .map(|c| {
            let mut upper = c.to_uppercase();
            let first = upper.next().unwrap_or(c);
            if upper.next().is_some() {
                c
            } else {
                first
            }
        })
        .collect()
}

/// 镜像 `FilePath.Parse`：不含 `%`、不以 `/` 开头、无反斜杠、≤2048 字符、≤32 段。
pub fn parse_path(path: &str) -> Result<Vec<String>> {
    if path.is_empty()
        || path.encode_utf16().count() > 2048
        || path.starts_with('/')
        || path.contains('\\')
        || path.contains('%')
    {
        return Err(AppError::Validation("文件路径不合法。".into()));
    }
    let segments: Vec<&str> = path.split('/').collect();
    if segments.len() > 32 || segments.iter().any(|segment| !valid_name(segment)) {
        return Err(AppError::Validation("文件路径不合法。".into()));
    }
    Ok(segments
        .iter()
        .map(|segment| (*segment).to_string())
        .collect())
}

/// 镜像 `FileNodesController.ValidNameForKind`；kind 与服务端枚举一致：
/// 0 文件夹、1 Markdown、2 HTML、3 图片。
pub fn valid_name_for_kind(name: &str, kind: i64) -> bool {
    let lower = name.to_ascii_lowercase();
    match kind {
        0 => true,
        1 => lower.ends_with(".md"),
        2 => lower.ends_with(".html"),
        3 => matches!(
            std::path::Path::new(&lower)
                .extension()
                .and_then(|value| value.to_str()),
            Some("png" | "jpg" | "jpeg" | "gif" | "webp")
        ),
        _ => false,
    }
}

/// 相对图片路径解析（§9.3）：拒绝绝对路径、反斜杠、查询/片段、冒号与控制字符。
pub fn safe_relative_asset(document_dir: &[String], reference: &str) -> Option<Vec<String>> {
    if reference.is_empty()
        || reference.starts_with('/')
        || reference.contains('\\')
        || reference.contains('?')
        || reference.contains('#')
        || reference.contains(':')
        || reference.chars().any(char::is_control)
    {
        return None;
    }
    let mut parts = document_dir.to_vec();
    for segment in reference.split('/') {
        match segment {
            "" | "." => {}
            ".." => {
                parts.pop()?;
            }
            other => {
                if !valid_name(other) {
                    return None;
                }
                parts.push(other.to_string());
            }
        }
    }
    Some(parts)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn valid_name_matches_dotnet_rules() {
        assert!(valid_name("guide.md"));
        assert!(valid_name("中文 文档.md"));
        assert!(!valid_name(""));
        assert!(!valid_name("   "));
        assert!(!valid_name(" leading"));
        assert!(!valid_name("trailing."));
        assert!(!valid_name("."));
        assert!(!valid_name(".."));
        assert!(!valid_name("a/b"));
        assert!(!valid_name("a\\b"));
        assert!(!valid_name("a<b"));
        assert!(!valid_name("a\u{0007}b"));
        assert!(!valid_name(&"x".repeat(201)));
    }

    #[test]
    fn normalization_matches_dotnet_invariant_culture() {
        assert_eq!(normalize_name("guide.md"), "GUIDE.MD");
        assert_eq!(normalize_name("中文"), "中文");
        // .NET ToUpperInvariant 的单字符映射不会把 ß 展开成 SS；
        // Rust 的 to_uppercase 会，所以这里必须保留原字符。
        assert_eq!(normalize_name("straße.md"), "STRAßE.MD");
        // 组合字符先做 FormC 再大写。
        assert_eq!(normalize_name("e\u{0301}.md"), "É.MD");
    }

    #[test]
    fn parse_path_matches_server_limits() {
        assert_eq!(parse_path("a/b/c.md").unwrap(), vec!["a", "b", "c.md"]);
        assert!(parse_path("/absolute").is_err());
        assert!(parse_path("a\\b").is_err());
        assert!(parse_path("a%20b").is_err());
        assert!(parse_path("a/../b").is_err());
        assert!(parse_path("").is_err());
        assert!(parse_path(&vec!["a"; 33].join("/")).is_err());
    }

    #[test]
    fn kind_rules_and_relative_assets() {
        assert!(valid_name_for_kind("notes.md", 1));
        assert!(!valid_name_for_kind("notes.md", 2));
        assert!(valid_name_for_kind("photo.PNG", 3));
        assert!(!valid_name_for_kind("notes.txt", 3));
        let base = vec!["docs".to_string()];
        assert_eq!(
            safe_relative_asset(&base, "./images/a.png").unwrap(),
            vec!["docs", "images", "a.png"]
        );
        assert_eq!(
            safe_relative_asset(&base, "../shared/a.png").unwrap(),
            vec!["shared", "a.png"]
        );
        for bad in ["/etc/passwd", "../..", "a\\b", "a.png?x", "a.png#x", "C:/x"] {
            assert!(safe_relative_asset(&base, bad).is_none(), "{bad}");
        }
    }
}
