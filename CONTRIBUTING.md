# 贡献指南

欢迎参与 Cairn 的开发与文档维护。提交变更前请先阅读项目首页与协作规范，确保实现、安全边界、文档与验证口径保持一致。

## 1. 开始之前

- 阅读 [README.zh-CN.md](README.zh-CN.md)（或英文版 [README.md](README.md)）与 [文档总索引](docs/README.md)。
- 详细阅读 [Coding Agent 协作与文档治理指南](docs/guides/coding-agent-guide.md) 与 [AGENTS.md](AGENTS.md)（纯英文工程规则）。
- 涉及认证、配对、沙箱隔离或打包变更前，先查阅对应的常青架构文档：`01`–`03`。

## 2. 分支与提交规范

- 使用短期主题分支（如 `feat/share-ttl`、`fix/pair-origin`、`docs/sync-guide`），保持 `main` 分支可审阅。
- 提交信息使用约定式前缀：`feat:`、`fix:`、`docs:`、`test:`、`chore:`，清晰描述变更意图。
- 每个提交或 PR 聚焦一个可独立验证的内聚问题，并同步附上对应测试与文档更新。

## 3. 本地构建与校验

以下命令与 [CI 流水线](.github/workflows/ci.yml) 和[协作指南](docs/guides/coding-agent-guide.md)保持一致，请按改动范围执行。

### 文档与打包脚本

```bash
bash -n .github/scripts/check-release-assets.sh deploy/macos/scripts/*.sh scripts/package_linux_server.sh
python3 scripts/check_docs_links.py --include-archive
python3 scripts/test_check_docs_links.py
python3 scripts/test_packaging_scripts.py
```

### Web、Viewer 与 Desktop 预置资源

```bash
npm --prefix web ci
npm --prefix viewer ci
npm --prefix desktop ci
npm --prefix web run typecheck
npm --prefix web test
npm --prefix web run build
npm --prefix viewer run build
node desktop/stage.mjs
```

### Rust CLI 与离线 Skill 打包

```bash
cargo fmt --manifest-path cli/Cargo.toml --check
cargo clippy --manifest-path cli/Cargo.toml --all-targets -- -D warnings
cargo test --manifest-path cli/Cargo.toml --locked
cargo build --locked --manifest-path cli/Cargo.toml
python3 scripts/test_package_skill.py
```

### Rust Desktop 客户端

```bash
cargo fmt --manifest-path desktop/src-tauri/Cargo.toml --check
cargo clippy --manifest-path desktop/src-tauri/Cargo.toml --all-targets -- -D warnings
cargo test --manifest-path desktop/src-tauri/Cargo.toml --locked
```

### `.NET 10` 服务端与 PostgreSQL 18

运行前请准备 PostgreSQL 18 测试实例（见 `.github/workflows/ci.yml` 中的临时集群步骤，或通过 `CAIRN_TEST_PG_ADMIN_CONNECTION_STRING` 指向测试实例）：

```bash
dotnet tool restore
dotnet restore Cairn.slnx --locked-mode
ConnectionStrings__Main="Host=127.0.0.1;Port=<port>;Database=cairn;Username=postgres;Password=postgres" \
  dotnet ef migrations has-pending-model-changes --project src/Cairn.Server
CAIRN_TEST_PG_ADMIN_CONNECTION_STRING="Host=127.0.0.1;Port=<port>;Database=postgres;Username=postgres;Password=postgres" \
  dotnet test --project tests/Cairn.Server.Tests/Cairn.Server.Tests.csproj -c Release
```

最后执行空白字符检查：

```bash
git diff --check
```

## 4. 文档、编码与硬耦合保护

- **文件编码与行尾**：仓库内所有文本、Markdown 与脚本文件统一采用 **UTF-8（无 BOM）** 与 **LF** 换行。
- **语言分工**：[AGENTS.md](AGENTS.md) 全篇必须使用纯英文；[README.md](README.md) 为英文开源首页；[README.zh-CN.md](README.zh-CN.md)、本文件及 `docs/` 正文使用中文（代码符号、配置键与 CLI 参数保留精确英文原名）。
- **跨栈锁文件同步**：增删或升级依赖时必须同步提交 `packages.lock.json`、`package-lock.json` 与 `Cargo.lock`。
- **桌面端版本号 5 处同步**：升级版本时必须同步更新 `desktop/package.json`、`desktop/src-tauri/tauri.conf.json`、`desktop/src-tauri/Cargo.toml`、`desktop/src-tauri/Cargo.lock` 与 `desktop/src-tauri/src/commands.rs` 中的版本常量及测试断言。
- **编译期硬耦合资源保护**：严禁随意移动、重命名或单边修改 `src/Cairn.Server/Mcp/CairnAccessPolicy.md`、`src/Cairn.Server/AgentInstructions/BuiltInAgentRuleTemplates.md` 与 `skills/cairn/SKILL.md` 中的访问策略段落。
- **零断链门禁**：新增、移动或修改文档后，必须通过 `python3 scripts/check_docs_links.py --include-archive` 与 `python3 scripts/test_check_docs_links.py`。

## 5. 安全与脱敏规则

- Cairn 为严格单用户工作区：请勿引入多租户、多用户、权限组矩阵或企业门户路径。
- 严格保持默认鉴权、转发头前 Socket 判定、回环 `Host:Port` + 全局防伪、一次性密钥哈希存储与原子抢占、以及预览/分享/`Sites` 响应级沙箱隔离。
- 严禁向代码、文档、示例配置、测试夹具或截图中提交任何真实密钥、令牌、证书私钥、数据库密码、`.env`、真实部署配置或内部环境标识。

## 6. Pull Request 要求与开源协议

- 在 PR 中说明要解决的问题、最终行为、实际运行并验证通过的命令与覆盖范围，以及尚未验证的环境或已知限制。
- 涉及认证、配对、沙箱隔离、数据库迁移或跨端契约变更时，请同步更新对应架构文档与测试。
- 提交到本仓库的贡献默认遵循 [MIT License](LICENSE)。
