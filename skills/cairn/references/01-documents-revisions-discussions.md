# 文档、修订与讨论

先用 `cairn workspaces` 获取工作空间 UUID，再用 `cairn tree <workspace>`、`cairn node <workspace> <node>` 或 `cairn search [query] [--kind workspace|project|requirement|task|document|markdown|html|image|asset|site] [--tag <tag>] [--limit <1-50>] [--cursor <token>]` 定位内容。用 `cairn get <workspace> --node <node>` 读取文档并记录 stderr 上的 ETag。也可将 `--node <node>` 换成相对路径。

- 检索至少需提供 `query` 或 `--tag`；省略 `--kind` 时跨空间、项目、需求、任务、文档、附件与站点检索，`--kind` 忽略大小写并支持 `project`、`requirement`、`task`、`document` 等类型。`--limit` 范围为 `1..=50`，翻页时传入响应中的 `nextCursor` 作为 `--cursor`。不要把检索摘要或 AI 生成标签视为权威事实，引用或编辑前先用 `cairn get` 读取源文件。
- 使用 `cairn put <workspace> <path> <file> --create` 创建，或用 `--if-match <ETag>` 更新。遇到 `412` 时重新读取和核对当前内容。
- 使用 `revisions <workspace> <node>` 和 `revision-get <workspace> <revision>` 查看历史。用 `diff <workspace> <node> --base <revision>` 检查变化，得到确认后用 `restore <workspace> <node> <revision> --if-match <ETag>` 创建恢复修订。
- 使用 `discussions list <workspace> <node> [--revision <revisionId>]`（未指定 `--revision` 时自动读取节点当前修订）和 `discussions get <workspace> <node> <thread>` 查询讨论。回复通过 `POST /v1/workspaces/{workspace}/files/nodes/{node}/discussions/{thread}/comments` 创建。删除评论前须读取当前评论 ETag。
