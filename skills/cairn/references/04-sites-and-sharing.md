# 站点与访客分享

先用 `cairn sites` 获取站点 UUID，或通过 `POST /v1/sites` 创建站点。首次发布使用 `cairn publish <site-id> <path> --create`，后续发布使用 `cairn publish <site-id> <path> --if-release <release-id>`。输入为 HTML 或含入口页面的 ZIP。发布对应 `POST /v1/sites/{siteId}/releases`，首发使用 `If-None-Match: *`，更新使用当前发布的 ETag。确认发布范围与当前版本，再执行上传或回滚。

## 知识分享

| 范围 | CLI | REST 创建路径 |
| --- | --- | --- |
| 整个工作空间 | `cairn shares create <workspace> --access-code-stdin` | `/v1/workspaces/{workspaceId}/shares` |
| 节点与子页 | `cairn shares create <workspace> --node <node> --include-subpages --access-code-stdin` | `/v1/workspaces/{workspaceId}/files/nodes/{nodeId}/shares` |
| 单页 | `cairn shares create <workspace> --node <node> --access-code-stdin` | 同一节点路径，`includeSubpages: false` |

使用 `shares list` 查看全部链接，或加 `--workspace` 和可选的 `--node` 仅查看对应范围。通过 `shares pause|resume|disable <link-id>` 管理已签发的链接，对应 `PUT /v1/shares/{linkId}/state` 的 `paused`、`active` 或 `disabled`。访客 URL 以 `/share/` 开头。相对 URL 应拼接到所有者指定的可访问服务端根地址。

## 站点短链

`cairn sites links <site-id> create --enable-sharing --access-code-stdin` 将站点设为仅短链访问并签发首条链接，对应 `PUT /v1/sites/{siteId}/sharing`。之后用 `create --access-code-stdin` 签发额外链接，对应 `POST /v1/sites/{siteId}/public-links`。使用 `list` 查看已签发链接，`pause|resume <link-id>` 分别提交 `paused` 或 `active` 到 `PUT .../public-links/{linkId}/state`，`disable <link-id>` 调用 `DELETE .../public-links/{linkId}`。访客 URL 使用 `/p/`，配置独立站点域名时以返回的绝对 URL 为准。

知识与站点创建命令均可用 `--duration-hours` 设置期限。REST 创建使用 `durationHours` 和可选 `accessCode`。直接调用 REST 时，仅从受信任输入在内存中组装请求体。暂停可恢复，停用或撤销为永久操作。
