# 机密库

所有者在 Web「机密库 → Agent 与 CLI」中，用库口令为一台已配对的 `cairn` CLI 设备签发限时授权（1 小时至 30 天）。授权期间可批量整理机密，但任何命令都读不到值、长度或摘要。桌面端、个人 MCP 令牌和浏览器会话不能使用这些接口，通用 `cairn request` 也会拒绝 `/v1/vault` 路径。

- `cairn vault status`：确认本设备是否持有有效授权。返回 `vault_cli_grant_required` 时，请所有者在 Web 授权，不要尝试其他途径。
- `cairn vault list [--query] [--folder] [--tag] [--trashed] [--page]`、`show <id>`、`diff <id> <版本> [--target <版本>]`：只返回元数据、字段名和字段是否变化。
- `cairn vault create --type password|token|text --title <标题> [--folder] [--tag]... [--username] [--url]`：值只能来自 `--value-stdin`、`--value-env <变量>`、`--value-file <路径>` 或 `--generate [--length 16..128]`。生成的值不输出，所有者需要时在 Web 中查看。
- `cairn vault update <id> [--title] [--folder] [--tag]... | --clear-tags [值来源]`：写入新版本，自动读取并携带当前 revision。
- `cairn vault disable|enable|trash|restore <id>`：停用、启用、移入回收站或恢复。永久清除、版本前滚、笔记关联和后台摘要授权只在 Web 完成。
- `cairn vault inspect-source --from-dotenv <文件>`：只在本地列出键名和空值标记，不发送任何内容。
- `cairn vault import --from-dotenv <文件> [--key <KEY>]... [--folder] [--tag]... [--type token|text] [--dry-run]`：以键名作标题，按类型、标题和目录 upsert，单批最多 100 条，值不变则不写。`--dry-run` 只报告 `would_create`、`would_update` 和 `unchanged`。
- `cairn vault compare --from-dotenv <文件> [...]`：返回 `match`、`drift`、`missing` 或 `ambiguous`。同一条目 15 分钟内连续 5 次不一致会冷却 15 分钟（`cooldown`）。

使用要求：

- 先 `inspect-source` 并向所有者确认要导入的键、目录和标签，再 `--dry-run`，最后正式导入。
- 不要在命令参数、输出、日志、提交或文档中出现机密值。不要用 `echo` 拼接值，也不要把值写入新的临时文件。
- 冲突（HTTP 409/412）时重新 `show` 后再决定，不要循环重试。授权到期、被撤销、库口令更换、设备撤销或主机停用后，等待所有者重新授权。
