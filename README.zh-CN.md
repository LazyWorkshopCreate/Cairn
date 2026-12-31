<div align="center">
  <img src="desktop/src-tauri/icons/icon.png" alt="Cairn 图标" width="64" height="64">
  <h1>Cairn</h1>
  <p>
    <strong>个人自托管、单用户、本地优先的知识库、静态站点与任务工作台。</strong><br />
    一次性密钥安全配对 · 知识库三级分享与双模式站点隔离 · 桌面端 / CLI / Agent Skill 协同
  </p>
  <p>
    <a href="https://cairn.lazyworkshop.site/">产品官网</a> ·
    <a href="#快速开始">快速开始</a> ·
    <a href="#核心能力">核心能力</a> ·
    <a href="#目录结构">目录结构</a> ·
    <a href="docs/releases/v0.1.0-rc.5.md">发布说明</a> ·
    <a href="CONTRIBUTING.md">贡献指南</a> ·
    <a href="README.md">English</a>
  </p>
</div>

---

## 为什么选择 Cairn？

**Cairn**（意为“路标石堆”）是一个专为唯一所有者打造的**个人知识库、静态站点发布与任务管理工作台**：既可以装在个人电脑本地开箱即用，也可以部署在局域网主机、NAS 或**公网云端 Linux 服务器**上，工作台与管理 API 始终严格要求配对后访问，同时支持受控的**知识库三级外部分享**与**静态站点（`Sites`）独立托管**。

- **专为唯一所有者设计**：所有数据表与界面围绕唯一 `LocalOwner` 服务，外部分享与公开静态站点在独立只读与响应级沙箱边界内运行，管理 Cookie 与访客页面彻底隔离。
- **本地优先与公网强配对**：仅经校验的本机回环直连浏览器提供免密引导；任何非回环桌面端、CLI、远端或公网浏览器都必须经过一次性密钥配对或 `PersonalOidc` 单 Owner 登录，未登录访客默认展示零数据中英双语产品落地页（`/` 与 `/welcome`）并提供独立 `/login` 入口。
- **全套隔离标识**：默认监听 `18760` 端口，Bundle ID 为 `io.cairn.desktop`，深链接协议为 `cairn://`，系统密钥库服务为 `cairn-desktop` / `cairn-cli`，便于与本机其他工作区工具干净共存。

## 核心能力

1. **知识库与三级安全分享（`/share/{slug}`）**
   - 多个人空间（`DefaultWorkspaceId` 可新建/切换/归档）、64 层目录树（`TreeVersion` 并发保护）、CodeMirror 6、Markdown + Mermaid + KaTeX、历史版本/Diff/恢复、划词批注。
   - 合并侧栏工作台与可选「文件树 / 摘要列表」双浏览模式、移动端完整适配，以及基于 CJK Bigram 分词、`search_documents` 统一投影、快慢双轨索引与桌面端离线 FTS5 降级的全局搜索（`Ctrl/⌘ K`，无 `DEEPSEEK_API_KEY` 时内置本地确定性安全扫描）、资源级 Agent 规则与模板。
   - 四类 HTTP 响应级工作台预览沙箱（文本 `nosniff`、附件禁用 `.svg`/可执行文件并强制 `sandbox; default-src 'none'`、媒体 `Range`、自托管 `/_viewer/pdf/` PDF.js `MessageChannel` 隔离与 HTML 沙箱；`.pptx` 走附件下载）。
   - **整库 / 目录或父页含子页 / 单篇文档三级 `/share/{slug}` 外部分享**（可选 PBKDF2 访问码、有效期、暂停/启用/禁用，渲染于无脚本 `<iframe srcdoc>`）。
2. **静态 HTML 站点（`Sites`）**
   - 静态 HTML/ZIP 版本发布与一键回滚、历史预览、安全扫描与可选 AI 摘要。
   - `Private` / `/p/{slug}` 密码短链 / `Direct Public` 三种可见性、自定义子域名与冷却保留、单站点 `SiteCspPolicy`、站点 Agent 规则。
   - 双模式自适应隔离：未配置 `CAIRN_SITES_BASE_URL` 时回退为主域 `/s/{siteId}/` 无源沙箱（无 `allow-same-origin`）；配置独立域名时与管理域分离并拦截 `/v1/*`、`/mcp`、`/pair-web`、`/connect/*`（`404`）。
3. **任务管理、工作流与负荷分析**
   - 多级项目树（可关联知识空间与站点）、独立任务与「需求 → 子任务」严格两级拆解、自定义状态工作流。
   - Story Points（预估/消耗/完成自动结清/负数冲正）、标签、富文本与动态、附件全屏预览、文档/Git/发布引用。
   - 列表/看板/甘特图、软件发布台账、自定义统计报表及 `Asia/Shanghai` 自然日维度个人负荷仪表盘下钻。
4. **个人机密库与 Agent 托管机密**
   - 每版 AES-256-GCM 信封加密、钥槽由主机保管，独立库口令、按标签页解锁、无值审计、私有笔记关联、版本与回收站、加密备份与隔离恢复。
   - 几十上百条机密可交给 AI Agent 打理：限时授权一台已配对的 `cairn` CLI 设备后，`cairn vault` 可新建、整理、从 `.env` 导入并比对本地值，但永远读不到值、长度或摘要。
5. **单 Owner 安全认证、一次性配对与 `PersonalOidc`**
   - 全路由默认鉴权，在 `UseForwardedHeaders` 前捕捉原始 Socket 来源判定代理流量；公网 `CAIRN_PUBLIC_BASE_URL` 与 `CAIRN_SITES_BASE_URL` 强制 `https://` 与 HSTS。
   - 单事务签发与抢占 SHA-256 哈希短时一次性密钥：桌面端走 `cairn://pair?s=...&k=...`，远端/公网浏览器走 Fragment 链接 `/pair-web#k=...` 并经用户确认 `POST` 换发 Host-only `HttpOnly` 会话。
   - 支持 Google OIDC、GitHub OAuth 2.0（Classic / GitHub App）与自定义 OIDC 多提供商配置（数据库密钥加密存储、两阶段绑定/解绑、`CAIRN_DISABLE_DB_EXTERNAL_AUTH` 应急回退），支持桌面端与 `cairn auth login` 的原生 BFF `external_browser_login` grant（PKCE `S256`），以及可选的 `CAIRN_AUTH_MODE=PersonalOidc` 单 `(iss, sub)` 锁定登录（回环免登默认关闭）。
6. **跨平台桌面端、`cairn` CLI、离线 Skill 与 `/mcp`**
   - **Tauri 2 桌面客户端（`io.cairn.desktop`）**：冷热启动 `cairn://pair` Deep Link、窗口关闭前缓冲落盘，以及「网络离线 / 租约到期 / 已撤销保全草稿」三态离线体验与 SQLCipher + XChaCha20 Blob + Outbox 冲突恢复闭环。
   - **CLI 与离线 Skill**：基于 `CanonicalOriginResolver` 提供动态 `/agent-setup.md` 与 `cairn auth pair --server <url> --code-stdin`，内置 4 个目标平台（`windows-x64`、`macos-arm64`、`macos-x64`、`linux-x64`）的 Skill + CLI 离线压缩包。
   - **Remote `/mcp`**：提供个人具名 MCP 令牌（`cairn-mcp-token`）及完整知识/任务/`Sites` 工具集（86 个工具）。
7. **便携 PostgreSQL 18 运行时与多平台部署**
   - 支持内嵌便携 PostgreSQL 18 与外部 PostgreSQL 18 双模式，以及 `cairn-server backup` / `restore`（写冻结一致性快照 + `--revoke-all-sessions`）。
   - 提供 Linux `.tar.gz`/`.deb`（非 root `systemd` 与私有 `libpq`）、Windows NSIS（服务端 + 桌面端 + `CairnLauncher`）、macOS `.pkg`/`.dmg`（控制台 `LaunchAgents`）、Docker Compose 与 Caddy/Nginx 公网 TLS 反代模板。

## 快速开始

### 1. 下载发行包并校验

从 [GitHub Releases](https://github.com/LazyWorkshopCreate/Cairn/releases) 下载对应平台安装包与 `SHA256SUMS`，安装前请先校验完整性（示例）：

```bash
sha256sum --check SHA256SUMS --ignore-missing
```

产品官网：<https://cairn.lazyworkshop.site/>。各平台产物清单、默认端口（`http://127.0.0.1:18760`）与升级说明见 [v0.1.0-rc.5 发布说明](docs/releases/v0.1.0-rc.5.md) 和 [03 · 跨平台打包与平台方案](docs/architecture/03-packaging-and-platforms.md)。

> **RC 签名提示**：当前 `v0.1.0-rc.5` 候选版本尚未配置商业代码签名证书——Windows `.exe` 安装包未签名，macOS `.pkg` / `.dmg` 采用 ad-hoc 签名且未公证。安装与运行前请务必通过 `SHA256SUMS` 校验下载文件。

### 2. Docker Compose 快速部署

仓库在 `deploy/` 下提供 Docker Compose 与公网反代模板：

1. 复制 [deploy/.env.example](deploy/.env.example) 为 `deploy/.env` 并填写必要的数据库连接与域名配置（切勿提交 `.env`）。
2. 参考 [deploy/compose.yaml](deploy/compose.yaml) 启动服务端与 PostgreSQL 18 容器。
3. 公网部署请结合 [deploy/Caddyfile.example](deploy/Caddyfile.example) 或 [deploy/nginx.conf.example](deploy/nginx.conf.example) 配置 HTTPS 反代，并准确设置 `CAIRN_PUBLIC_BASE_URL`、`CAIRN_KNOWN_PROXIES`（及可选 `CAIRN_SITES_BASE_URL`）。
4. 首次配对请通过 `cairn-server` 本地 IPC 生成一次性配对链接（参见[打包与平台方案](docs/architecture/03-packaging-and-platforms.md#部署入口与构建验收)）。

## 目录结构

```text
Cairn/
├── src/Cairn.Server/      # .NET 10 单体个人服务端（API + Workers + 内嵌 web/dist 与 /_viewer/pdf/ + Skill ZIP）
├── tests/Cairn.Server.Tests/
├── web/                   # Vue 3 + TypeScript 个人工作台前端（含独立 share 分享页入口）
├── viewer/                # 自托管 PDF.js（挂载 /_viewer/pdf/）
├── desktop/               # Tauri 2 桌面客户端（io.cairn.desktop，含 SQLCipher + Outbox 离线引擎）
├── cli/                   # Rust `cairn` CLI
├── skills/cairn/          # Agent Skill（SKILL.md / API.md / references）
├── deploy/                # Windows NSIS / macOS .pkg & .dmg / Linux systemd、Compose 与公网反代模板
├── landing/               # 中英双语静态产品落地页（零构建，自包含资产）
├── scripts/               # 打包、Skill 构建与文档断链校验脚本
└── docs/                  # 架构规范、协作指南与版本发布说明
```

## 文档导航

- [文档总索引](docs/README.md)
- [贡献指南](CONTRIBUTING.md)
- [Coding Agent 协作与文档治理指南](docs/guides/coding-agent-guide.md)
- [公开仓库同步规则与来源](docs/guides/public-repository-sync.md)
- [个人机密库使用与恢复](docs/guides/personal-vault.md)
- [v0.1.0-rc.5 发布说明](docs/releases/v0.1.0-rc.5.md)
- [v0.1.0-rc.4 发布说明](docs/releases/v0.1.0-rc.4.md)
- [v0.1.0-rc.3 发布说明](docs/releases/v0.1.0-rc.3.md)
- [v0.1.0-rc.2 发布说明](docs/releases/v0.1.0-rc.2.md)
- [v0.1.0-rc.1 发布说明](docs/releases/v0.1.0-rc.1.md)
- [Cairn 视觉识别与图标规范](docs/guides/visual-identity/README.md) · [工作台交互设计稿与布局对比](docs/guides/visual-identity/workbench/README.md)
- [01 · 系统总览、产品边界与共存隔离规范](docs/architecture/01-overview-and-boundaries.md)
- [02 · 认证模型、一次性配对协议与 OIDC 登录](docs/architecture/02-pairing-auth-and-oidc.md)
- [03 · 跨平台打包、便携 PostgreSQL 与预览/站点/分享隔离方案](docs/architecture/03-packaging-and-platforms.md)
- [Cairn 桌面客户端](desktop/README.md) · [Cairn CLI](cli/README.md) · [Cairn Agent Skill](skills/cairn/SKILL.md)

## 开源协议

本项目基于 [MIT License](LICENSE) 开源。
