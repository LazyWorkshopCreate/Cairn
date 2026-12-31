# Cairn CLI

`cairn` 是单所有者 Cairn 服务端的命令行客户端。支持 Windows x64、macOS ARM64、macOS x64 和 Linux x64 离线 Skill 包。下载入口和校验值见服务端的 `/downloads`，安装说明见同一服务端的 `/agent-setup.md`。解压后将 `cairn/assets/` 加入 `PATH`，并运行 `cairn --version` 核对版本。

## 配对和凭据

```sh
cairn auth pair --server https://cairn.example.com --code-stdin
cairn auth status
cairn auth logout
```

由所有者在服务端签发一次性 CLI 配对密钥，通过受信任的标准输入交给 CLI。授权写入 OS Keyring 的 `cairn-cli` 服务，后续自动轮换。设备凭据可以注销自身。个人 MCP 令牌在已配对的浏览器中管理。

`--server` 或 `CAIRN_URL` 优先于已保存的默认值，回退地址为 `http://127.0.0.1:18760`。配对后的默认地址仅在凭据写入成功后更新。公网必须使用 HTTPS。`http://127.0.0.1`、`http://localhost` 和 `http://[::1]` 可直接使用。RFC 1918、CGNAT 或仅解析至这些网段的 `.local` 地址须通过 `--allow-private-http` 同意对应的协议、主机和端口。配对成功会记住该来源的同意。WSL2 使用 Windows 凭据管理器时，Windows 与 WSL 通过同一 Cairn 专用目录和锁协调刷新。使用 `CAIRN_CONFIG_DIR` 可指定另一配置目录。

## 命令

| 任务 | 命令 |
| --- | --- |
| 知识库导航与文档 | `workspaces`、`tree`、`link-audit`、`get`、`put`、`node`、`search`、`delete` |
| 历史与讨论 | `revisions`、`revision-get`、`diff`、`restore`、`discussions` |
| 任务和统计 | `projects`、`requirements`、`tasks`、`workflows`、`releases`、`analytics`、`task-attachment` |
| 站点和外部访问 | `sites`、`publish`、`shares`、`sites links` |
| 资源规则 | `agent-rules get workspace|project|site`、`agent-rules set`、`agent-rules templates` |
| 机密库（需机主在 Web 授权本设备，永不返回值） | `vault status`、`list`、`show`、`diff`、`create`、`update`、`disable`、`enable`、`trash`、`restore`、`import`、`compare`、`inspect-source` |
| REST API | `request <METHOD> <PATH>`，支持 `--body-file -`、`--if-match`、`--response-meta`、`--output` |

```sh
cairn tree "$WORKSPACE_ID" --recursive --format tree
cairn tree "$WORKSPACE_ID" --parent "$FOLDER_ID" --max-depth 3 --kind markdown --format paths
cairn publish "$SITE_ID" index.html --create
cairn publish "$SITE_ID" index.html --if-release "$RELEASE_ID"
cairn shares create "$WORKSPACE_ID" --label "对外只读" --access-code-stdin
cairn shares create "$WORKSPACE_ID" --node "$NODE_ID" --include-subpages --access-code-stdin
cairn shares create "$WORKSPACE_ID" --node "$NODE_ID" --access-code-stdin
cairn shares edit "$LINK_ID" --label "已续期" --expiry-mode set-duration --duration-hours 168 --access-code-mode set --access-code-stdin
cairn sites links "$SITE_ID" create --enable-sharing --access-code-stdin
cairn vault import --from-dotenv .env --folder prod --dry-run
cairn vault create --type token --title GITHUB_TOKEN --value-env GITHUB_TOKEN
```

使用 `cairn <command> --help` 查看参数。通过 `request` 提交包含 `accessCode` 的访客链接 JSON 时，使用 `--body-file -` 从标准输入读取。分享和站点短链接口只接收 JSON 正文。`request` 不能访问 `/v1/vault` 路径。完整管理与访客链接流程见 [Skill 指南](../skills/cairn/SKILL.md)、[站点与分享](../skills/cairn/references/04-sites-and-sharing.md) 和 [机密库](../skills/cairn/references/07-vault.md)。

## 本地构建

```sh
cargo build --manifest-path cli/Cargo.toml --release --locked
python3 scripts/package_skill.py --platform linux-x64 --binary cli/target/release/cairn --output dist/cairn-skill-linux-x64.zip
python3 scripts/test_package_skill.py
```
