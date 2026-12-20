# 文档、修订与讨论

先用 `cairn workspaces` 获取工作空间 UUID，再用 `cairn tree <workspace>`、`cairn node <workspace> <node>` 或 `cairn search <query>` 定位内容。用 `cairn get <workspace> --node <node>` 读取文档并记录 stderr 上的 ETag。也可将 `--node <node>` 换成相对路径。

- 使用 `cairn put <workspace> <path> <file> --create` 创建，或用 `--if-match <ETag>` 更新。遇到 `412` 时重新读取和核对当前内容。
- 使用 `revisions <workspace> <node>` 和 `revision-get <workspace> <revision>` 查看历史。用 `diff <workspace> <node> --base <revision>` 检查变化，得到确认后用 `restore <workspace> <node> <revision> --if-match <ETag>` 创建恢复修订。
- 使用 `discussions list <workspace> <node>` 和 `discussions get <workspace> <node> <thread>` 查询讨论。回复通过 `POST /v1/workspaces/{workspace}/files/nodes/{node}/discussions/{thread}/comments` 创建。删除评论前须读取当前评论 ETag。
