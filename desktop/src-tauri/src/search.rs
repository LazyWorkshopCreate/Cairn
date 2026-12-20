use crate::error::Result;
use rusqlite::{params_from_iter, types::Value, Connection};
use serde::Serialize;
use std::collections::HashSet;

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct SearchHit {
    pub node_id: String,
    pub workspace_id: String,
    pub name: String,
    pub snippet: String,
}

/// 本地全文索引（§6.4）：trigram 支持 ≥3 字符的中文子串；1–2 字符或
/// SQLite 不带 FTS5/trigram 时回退到 LIKE '%q%'，与服务端策略一致。
///
/// 可读范围直接下推到 SQL 的 `workspace_id IN (...)`：租约过期或已撤销的空间
/// 若不过滤，它们的命中会先占满 `LIMIT`，把可读空间的命中挤掉（§7.5）。
pub fn search(
    connection: &Connection,
    query: &str,
    limit: i64,
    lease_days: u64,
) -> Result<Vec<SearchHit>> {
    let query = query.trim();
    if query.is_empty() {
        return Ok(Vec::new());
    }
    let readable = crate::sync::offline_readable(connection, lease_days)?;
    if readable.is_empty() {
        return Ok(Vec::new());
    }
    let mut ids: Vec<String> = readable.into_iter().collect();
    ids.sort_unstable();
    let in_clause = format!(
        "({})",
        ids.iter().map(|_| "?").collect::<Vec<_>>().join(",")
    );
    let limit = limit.clamp(1, 200);
    let limit_index = ids.len() + 2;
    let mut hits = Vec::new();
    let mut seen = HashSet::new();

    if query.chars().count() >= 3 && fts_available(connection)? {
        let match_query = format!("\"{}\"", query.replace(['"', '*'], ""));
        let sql = format!(
            "SELECT node_id, workspace_id, name, snippet(search_fts, 5, '<b>', '</b>', '…', 24)
                 FROM search_fts
                 WHERE search_fts MATCH ?1 AND workspace_id IN {in_clause}
                 ORDER BY rank LIMIT ?{limit_index}"
        );
        let mut statement = connection.prepare(&sql)?;
        let rows = statement.query_map(
            params_from_iter(arguments(Value::Text(match_query), &ids, limit)),
            map_hit,
        )?;
        collect(rows, &mut hits, &mut seen);
    }
    if hits.is_empty() {
        let pattern = format!("%{}%", query.replace(['%', '_'], ""));
        let sql = format!(
            "SELECT node_id, workspace_id, name,
                    substr(REPLACE(body, char(10), ' '), 1, 120)
             FROM search_fts
             WHERE (name LIKE ?1 OR description LIKE ?1 OR tags LIKE ?1 OR body LIKE ?1)
                 AND workspace_id IN {in_clause}
             LIMIT ?{limit_index}"
        );
        let mut statement = connection.prepare(&sql)?;
        let rows = statement.query_map(
            params_from_iter(arguments(Value::Text(pattern), &ids, limit)),
            map_hit,
        )?;
        collect(rows, &mut hits, &mut seen);
    }
    Ok(hits)
}

/// `?1` 前缀参数 + 可读空间 ID + `LIMIT`，与 SQL 中的 `?N` 顺序一致。
fn arguments(prefix: Value, ids: &[String], limit: i64) -> Vec<Value> {
    let mut values = Vec::with_capacity(ids.len() + 2);
    values.push(prefix);
    values.extend(ids.iter().cloned().map(Value::Text));
    values.push(Value::Integer(limit));
    values
}

fn map_hit(row: &rusqlite::Row<'_>) -> rusqlite::Result<SearchHit> {
    Ok(SearchHit {
        node_id: row.get(0)?,
        workspace_id: row.get(1)?,
        name: row.get(2)?,
        snippet: row.get(3)?,
    })
}

fn collect(
    rows: rusqlite::MappedRows<'_, impl FnMut(&rusqlite::Row<'_>) -> rusqlite::Result<SearchHit>>,
    hits: &mut Vec<SearchHit>,
    seen: &mut HashSet<String>,
) {
    for row in rows.flatten() {
        if seen.insert(row.node_id.clone()) {
            hits.push(row);
        }
    }
}

fn fts_available(connection: &Connection) -> Result<bool> {
    let definition: Option<String> = connection
        .query_row(
            "SELECT sql FROM sqlite_master WHERE name='search_fts'",
            [],
            |row| row.get(0),
        )
        .ok();
    Ok(definition
        .map(|value| value.to_ascii_uppercase().contains("VIRTUAL TABLE"))
        .unwrap_or(false))
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::db;

    fn workspace(connection: &Connection, id: &str, verified: &str) {
        connection
            .execute(
                "INSERT INTO workspaces (id,name,kind,role,sync_mode,local_state,last_verified_at)
                 VALUES (?1,'空间',0,3,'full','synced',?2)",
                rusqlite::params![id, verified],
            )
            .unwrap();
    }

    #[test]
    fn chinese_substring_and_short_query_fallback() {
        let dir = tempfile::tempdir().unwrap();
        let connection = db::open(&dir.path().join("knowledge.db")).unwrap();
        workspace(&connection, "ws-1", &crate::sync::now_seconds_public());
        connection
            .execute(
                "INSERT INTO search_fts (node_id, workspace_id, name, description, tags, body)
             VALUES ('n1','ws-1','演练文档','','[]','离线客户端正文内容')",
                [],
            )
            .unwrap();
        connection
            .execute(
                "INSERT INTO search_fts (node_id, workspace_id, name, description, tags, body)
             VALUES ('n2','ws-1','其它','','[]','无关内容')",
                [],
            )
            .unwrap();
        let long = search(&connection, "客户端正文", 10, 7).unwrap();
        assert!(long.iter().any(|hit| hit.node_id == "n1"), "中文子串应命中");
        assert!(!long.iter().any(|hit| hit.node_id == "n2"));
        let short = search(&connection, "离线", 10, 7).unwrap();
        assert!(short.iter().any(|hit| hit.node_id == "n1"));
        assert!(search(&connection, "  ", 10, 7).unwrap().is_empty());
        // 租约过期后本地索引不再返回命中（§7.5）。
        connection
            .execute("UPDATE workspaces SET last_verified_at='1'", [])
            .unwrap();
        assert!(search(&connection, "离线", 10, 7).unwrap().is_empty());
    }

    #[test]
    fn unreadable_hits_do_not_consume_the_limit() {
        let dir = tempfile::tempdir().unwrap();
        let connection = db::open(&dir.path().join("knowledge.db")).unwrap();
        workspace(&connection, "ws-old", "1");
        workspace(&connection, "ws-new", &crate::sync::now_seconds_public());
        // 过期空间排在前面且命中更多：若先 LIMIT 再过滤，可读空间的命中会被挤掉。
        for (node, workspace_id) in [
            ("old-1", "ws-old"),
            ("old-2", "ws-old"),
            ("new-1", "ws-new"),
        ] {
            connection
                .execute(
                    "INSERT INTO search_fts (node_id, workspace_id, name, description, tags, body)
                     VALUES (?1, ?2, '离线手册', '', '[]', '离线客户端正文')",
                    rusqlite::params![node, workspace_id],
                )
                .unwrap();
        }
        let hits = search(&connection, "离线手册", 2, 7).unwrap();
        assert_eq!(hits.len(), 1, "只返回可读空间的命中");
        assert_eq!(hits[0].node_id, "new-1");
        // 短查询走 LIKE 回退，同样必须先在 SQL 里限定空间。
        let short = search(&connection, "离线", 2, 7).unwrap();
        assert_eq!(short.len(), 1);
        assert_eq!(short[0].workspace_id, "ws-new");
    }
}
