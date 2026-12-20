# Cairn 接口速查

通过 `cairn auth pair --server <URL> --code-stdin` 初始化 CLI。CLI 使用 OS Keyring 管理设备凭据，可调用 `cairn request <METHOD> '/v1/…'` 访问已配对的同源管理 API。JSON 请求可用 `--body-file -` 从标准输入传入，版本约束可用 `--if-match` 或 `--if-none-match`，成功响应的 ETag 可用 `--response-meta` 读取。下载原始字节时用 `--output`。访客访问码使用专用 `--access-code-stdin` 参数。

| 功能 | CLI | REST 路径 |
| --- | --- | --- |
| 工作空间与文档 | `workspaces`、`tree`、`get`、`put` | `/v1/workspaces` 和 `/v1/workspaces/{workspaceId}/files` |
| 项目与任务 | `projects`、`requirements`、`tasks` | `/v1/projects` 及其任务子路由 |
| 静态站点 | `sites`、`publish` | `/v1/sites` |
| 访客链接 | `shares`、`sites links` | `/v1/shares` 和 `/v1/sites/{siteId}/public-links` |
| Agent 规则 | `agent-rules` | 资源下的 `agent-instructions` 及 `/v1/agent-rule-templates` |

Remote MCP 使用服务端 `/mcp` 和由所有者签发的个人 MCP 令牌。按请求选择 `cairn.read` 或 `cairn.write`，从运行时工具目录查询参数。规则工具包括 `resource_agent_instructions_get`、`resource_agent_instructions_set`、`agent_rule_template_list`、`agent_rule_template_save` 和 `agent_rule_template_delete`。

访问边界见 [Skill](SKILL.md)，分享与发布的具体契约见 [站点与分享](references/04-sites-and-sharing.md)。
