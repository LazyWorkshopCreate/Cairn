# 01 · 产品边界、模块裁剪与共存隔离规范

## 1. 系统总览

Cairn 采用「单用户个人服务端 + 多端按需配对接入 + 受控外部分享/静态站点发布」架构：个人电脑可在安装时选择仅装服务端、仅装客户端或两者全装；Linux 服务端既支持局域网/NAS 本地运行，也**一期即完整支持公网云服务器部署（通过 TLS 反向代理暴露 `https://cairn.example.com` 及可选 `https://*.sites.example.com`）**。

在公网部署下，管理工作台、`/v1/*` API、桌面端同步、CLI 与 `/mcp` **依然必须先完成一次性配对才可访问（无账密登录入口，未配对浏览器仅见零数据引导页）**；仅由 `LocalOwner` 主动开启且未过期的知识库分享链接（`/share/{slug}`）与公开/短链静态站点（`/p/{slug}`、`/s/{siteId}/`、`*.sites.*`）允许外部访客在隔离凭据与沙箱下只读访问。

```mermaid
flowchart TB
    subgraph PC1["个人电脑 A（Windows / macOS，选择：仅服务端 或 服务端+客户端）"]
        Tray["系统托盘守护进程 / cairn-server 唯一实例"]
        PG["便携式 PostgreSQL 18（127.0.0.1 动态固定端口 或 短路径 Unix Socket）"]
        API["自包含 .NET 10 Cairn.Server（API + Workers + 内嵌 web/dist 与 /_viewer/pdf/ + Skill ZIP）"]
        Store["单目录数据仓（pgdata / blobs / keys / downloads / server.json）"]
        LocalApp["本机桌面客户端（Tauri 2，用户会话自领本地引导票据写 Keyring）"]
        ServerCLI["维护 CLI（cairn-server pair / devices / backup / restore）"]
        Tray -->|"initdb 与优雅启停"| PG
        Tray -->|"托管监听与局域网开关"| API
        API --> PG
        API --> Store
        ServerCLI -->|"OS 身份校验本地 IPC（Named Pipe / Unix Socket）"| API
        LocalApp -->|"用户 ACL 票据自助配对与 127.0.0.1 访问"| API
    end

    subgraph PublicBox["Linux 个人主机 / NAS / 公网云 VPS（支持 TLS 反代公网部署）"]
        Proxy["TLS 反向代理（Caddy / Nginx：https://cairn.example.com + 可选 *.sites.example.com）"]
        LinuxServer["cairn-server（非 root systemd 或 Docker Compose + postgres:18）"]
        Proxy -->|"携带反代边界（禁止回环免登）"| LinuxServer
    end

    subgraph PC2["个人电脑 B / 远端设备与外部访客"]
        RemoteApp["桌面客户端（Tauri 2，SQLCipher + 加密 Blob + Outbox 离线缓存）"]
        RemoteBrowser["远端/公网个人浏览器（未配对拒绝；/pair-web#k=... 配对）"]
        Agent["Coding Agent + Skill + cairn CLI"]
        Visitor["外部访客浏览器（仅可访问已开启的 /share/slug 与 Sites）"]
    end

    API -.->|"1. 一次性绑定链接 cairn://pair?s=...&k=..."| RemoteApp
    LinuxServer -.->|"2. 终端 cairn-server pair 生成绑定链接 / 密钥"| RemoteApp
    LinuxServer -.->|"3. 一次性浏览器/CLI 配对凭据（公网须配对后访问）"| RemoteBrowser
    API -.->|"4. 动态 /agent-setup.md（无密钥指引）或 --code-stdin"| Agent
    RemoteApp -->|"Bearer Device Token（私网 HTTP 或公网 HTTPS）"| LinuxServer
    RemoteBrowser -->|"Host-only HttpOnly cairn_session（公网 Secure）"| Proxy
    Agent -->|"Bearer Device Token"| Proxy
    Visitor -->|"隔离只读（/share/slug、/p/slug、/s/siteId/、*.sites.*，剥离管理 Cookie）"| Proxy
    OIDC["外部 OIDC IdP（S7 PersonalOidc 可选启用）"] -.->|"OIDC Authorization Code + PKCE"| Proxy
```

> **单实例运维模型**：运行时仅允许一个守护进程托管 `pgdata/` 与 `blobs/`。在线状态下，`cairn-server pair / devices / backup / restore` 均通过受 OS 身份校验的本地 IPC（Unix Domain Socket 或 Windows Named Pipe）与唯一守护进程通信；禁止第二个进程并发打开同一便携式 PG 集群。

## 2. 完整保留 vs 剥离清单

### 2.1 知识库（100% 核心能力保留）

| 能力域 | 保留明细与受控边界 |
| --- | --- |
| **多个人空间与目录树** | 彻底废除上游 `OwnerUserId + kind='personal'` 唯一索引及 `PersonalWorkspaceService.EnsureCreatedAsync` 的 `SingleAsync` 单空间假设：唯一 `LocalOwner` 可创建并拥有任意多个私有工作空间，在 Owner 记录上单独持久化 `DefaultWorkspaceId`（首次冷启动幂等创建默认空间与根节点，支持新建第 N 个空间、重登保持、切换默认空间、归档非默认空间，以及桌面端选择同步空间）。多级目录树保留上游 `MaximumAncestorNodes = 64` 深度保护与 `TreeVersion` 乐观并发控制（Markdown/HTML 文档可挂接子页面）。 |
| **源码与富媒体编辑** | CodeMirror 6（Markdown / HTML 语法高亮）、源码/预览/分屏模式、双向滚动同步、`If-Match` ETag 乐观并发保存与 `412` 三方合并冲突弹窗（基线/本地/远端对比）。 |
| **正文与受控多格式预览** | 服务端 Markdig + HtmlSanitizer 净化、Mermaid（严格模式）、KaTeX 公式；文件上传与预览实施三层受控策略：<br>1. **可编辑源码**：`.md` / `.html`（上限 2 MB）；<br>2. **魔数签名校验的可内联预览资产**：常见图片、`.mp4` / `.mp3` / `.m4a`、`.pdf`（上限 10 MB）；<br>3. **白名单通用附件下载**：含 `.pptx` 等 Office、归档包、数据与代码文件（上限 100 MB）。<br>**严格保留 `FileContentValidator.BannedExtensions` 拒收 `.svg` 及可执行脚本等高危格式**；HTML 交互预览与自托管 PDF.js 壳采用响应级沙箱隔离（详见《03 · 跨平台打包》§2）。 |
| **知识库三级外部分享（`/share/{slug}`）** | 完整保留并扩展外部分享能力，覆盖三个粒度：<br>1. **整库知识空间分享**（`GET/POST /v1/workspaces/{workspaceId}/shares`，绑定空间根 `FileNode` 且 `IncludeSubpages = true`，`/share/{slug}` 自动以 `Workspace.Name` 为根标题展示完整空间目录与子页导航树）；<br>2. **目录或父文档 + 子页面子树分享**（`IncludeSubpages = true`，支持面包屑与子页面逐级跳转）；<br>3. **单篇文档/图片/附件分享**（`IncludeSubpages = false`，保留 `ShareAssetScope.ExtractAllowedAssetIdsAsync` 提取并放行正文内联引用资产，文档更新时同步刷新白名单）。<br>支持可选 `6–64` 位访问密码（PBKDF2-SHA256 `120,000` 次迭代校验后签发 `Path=/share/{slug}` 的 `HttpOnly` `cairn_share` Cookie）、`1–720` 小时或长期有效、`active` / `paused` / `disabled`（永久禁用不可恢复）状态管理，以及工作台集中查看/暂停/禁用全部分享链接的管理面板。 |
| **历史版本与批注** | 不可变修订版本时间线、相邻/跨版本源码与渲染对照（`@codemirror/merge`）、图片滑块/叠影 Diff、前向恢复与另存副本、正文块级划词批注与讨论串（`AuthorUserId` 统一归属 `LocalOwner`）。 |
| **检索与无模型确定性扫描** | PostgreSQL `to_tsvector('simple', ...)` 词法检索 + `ILIKE` + `pg_trgm` GIN 中日韩短词模糊召回（不承诺未配置的英文词干提取）。**保留上游 `FileIndexWorker` 在未配置 `DEEPSEEK_API_KEY`（`model_not_configured`）时的 `storeWithoutModel` 本地确定性安全扫描与分块落库**（写入 `SecurityScannedAt`，绝不绕过扫描将未知或高风险内容标为安全）；Web `/v1/search`、CLI 与 `/mcp` 统一长文末段与分块召回契约；配置 `DEEPSEEK_API_KEY` 后额外生成 AI 摘要与标签。 |
| **Agent 规则与离线同步** | 资源级 Markdown Agent 规则（工作空间、项目及站点三级，含内置模板与 `If-Match` 并发保护）、桌面客户端 SQLCipher + XChaCha20 Blob 本地缓存、本地 FTS5 检索与 Outbox 离线读写同步。 |

### 2.2 任务管理（100% 核心能力保留）

| 能力域 | 保留明细与单用户语义 |
| --- | --- |
| **项目与需求** | 多级项目树（含未完成任务统计、关联知识空间、**关联静态站点 `ReadableSites`**、项目 Agent 规则继承、归档）、需求管理（`draft` / `active` / `completed` / `canceled`、优先级、目标日期、标签、富文本、附件、关联文档、工作量汇总；彻底去除客户与影院字段及外键）。 |
| **两级任务模型与单用户归属** | 精确保留上游 `ProjectTask.RequirementId` 可空模型：**支持项目下直接创建独立任务（`RequirementId = null`）以及需求下拆解子任务，且任务不可再向下拆分子任务**。剥离多人指派选择器与头像墙后，任务、评论与修订的 `AuthorUserId` 统一写入 `LocalOwner`；`AssigneeId` 仅取 `LocalOwner`（已排期）或 `null`（待安排/收件箱）。完整保留自定义项目状态流转工作流、Story Points（预估、追加不可变消耗记录、任务完成自动结清剩余点数、负数红字冲正）、项目内标签及交集筛选、附件拖拽粘贴及独立全屏预览。 |
| **引用、来源审计与幂等回执** | 重构 `TaskReferenceResolver`：保留知识文档（`workspaceId` / `nodeId`）、Git 提交与软件发布（`release` / `result`）三类稳定引用；去除对已删 `workspace_members`/组授权表的 SQL 查询及仅 `Kind = 0` 目录祖先限制，改按 `LocalOwner` 空间归属与有效祖先链解析，覆盖挂接子文档、移动、归档与已删目标失效展示。完整保留 `RequestSourceAttribution`（区分 `Web` / `Desktop` / `CLI` / `MCP` 来源）与命令幂等回执（`CommandReceipts`）。 |
| **多视图、发布与统计下钻** | 列表视图（自定义列显隐与分页大小持久化）、状态看板、甘特图（周/月窗口与重叠汇总）、归档与高级搜索筛选；软件发布台账（去除 `AgentWriteProof`，**保留与 `Sites` 的版本发布关联**、部署/回滚、冲正与作废）；3 套内置统计仪表盘模板将上游「按负责人分组」卡片替换为「按项目 / 状态 / 待安排分布的个人负荷卡片」，同步保留自定义报表、指标明细下钻与 `task_date_trunc_shanghai` / `task_date_trunc_date` 时区截断函数。 |

### 2.3 静态站点托管与发布（`Sites`，100% 核心能力保留）

| 能力域 | 保留明细与单用户适配 |
| --- | --- |
| **版本化发布与回滚** | 支持上传静态 HTML 或 `.zip` 压缩包创建不可变 `SiteRelease` 与 `SiteAsset`（CLI `cairn publish <site-id> <path> --create \| --if-release`、`If-Match: "m<metadataVersion>"` 乐观并发）、历史版本在线预览、一键前向/回滚切换 `CurrentReleaseId`、本地确定性安全扫描与可选 DeepSeek 摘要/标签索引，以及彻底删除站点（`DELETE /v1/sites/{siteId}` 清理全部发布、文件与外链）。 |
| **三种可见性与访问控制** | 1. **仅自己访问（`Private`）**：仅已配对 `LocalOwner` 可通过 `POST /v1/sites/{siteId}/visit` 换取 2 分钟单次票据并建立 8 小时 `cairn_site_<siteId>` 会话访问（外部访客返回 `404`）；<br>2. **公开短链访问（`PublicLinksOnly`）**：支持生成多条可独立吊销的 `/p/{slug}` 短链（可选 `6–64` 位密码与 `1–720` 小时有效期，受 `SharingGeneration` 纪元锁防并发复活保护，换发 `cairn_public_<siteId>` 会话，关闭公开即吊销全部短链与会话）；<br>3. **直接公开与自定义子域（`Direct Public`）**：免密公开只读访问；在启用独立站点域与泛子域时支持绑定 `3–63` 位自定义子域名前缀（`<prefix>.sites.*`，释放后保留 30 天冷却表并随公开开关暂停/恢复解析）。 |
| **双模式域名与 CSP 能力治理** | 自适应承载模式（详见《03 · 跨平台打包》§2.4）：未配置 `CAIRN_SITES_BASE_URL` 时自动通过主域名 `/s/{siteId}/` 强制无源 `CSP: sandbox` 托管（零额外域名开箱可用）；配置独立 `CAIRN_SITES_BASE_URL`（及可选 `CAIRN_SITES_WILDCARD_ENABLED=true`）时按独立站点域 / 泛子域托管，并开放单站点 **`SiteCspPolicy`** 配置（`allowWasm`、`allowWorkers`、`allowSelfFrames` 及各最多 20 个外部 `https://` 的 `scriptOrigins` / `connectOrigins`，禁止填入私网/本机及 Cairn 自身主机）。 |
| **跨模块联动与工具** | 保留站点级 Markdown Agent 规则（`AgentResourceKind.Site` 及内置规则模板）、项目关联站点、软件发布关联站点、`cairn sites` / `cairn publish` CLI 命令及 Remote MCP `SiteTools`（移除多用户 `SiteMember`/`SiteGroupGrant` 与所有权移交）。 |

### 2.4 附加保留（Remote MCP `/mcp`）

- **个人静态/具名 Bearer 令牌**：保留 `/mcp` 远端 MCP 服务端与 `McpTokensController` / `McpTokenPanel` 具名个人引用令牌管理（OpenIddict client `cairn-mcp-token`，明文仅创建时展示一次，支持 `cairn.read` / `cairn.write` 作用域与 1–365 天有效期（默认 30 天），支持列出、先新建再切客户端再撤旧的轮换方式及独立吊销；`cairn-mcp` 静态/OAuth 标识与个人令牌统一纳入授权目录管理，严禁任何 `device` 或 `mcp` 令牌嵌套签发新令牌或配对码）。
- **程序集工具裁剪**：上游 `McpServiceCollectionExtensions.WithToolsFromAssembly` 与 `McpToolCatalog.BuildToolKinds` 会自动扫描程序集内全部工具，必须在 `S1` 彻底移除客服、企微、数字同事助手与 CI 审批工具类及其发现路径，**保留知识库、任务、站点（`SiteTools`）、规则与搜索工具**，确保 `/mcp` 的 `tools/list` 精确匹配个人版完整能力。
- **可选 DeepSeek 摘要索引**：不强依赖；配置 `DEEPSEEK_API_KEY` 即自动开启增量摘要/标签生成。

### 2.5 明确剥离的企业与多用户模块

| 裁剪范围 | 剥离内容 | 目的 |
| --- | --- | --- |
| **客服与外部客户** | `Support/`（工单、多门户、队列、服务时间、OTP/短信/邮件、帮助中心 `Help`、`SupportPortalSettingsSeeder`）、`support-portal` / `support-embed` / `support-sdk` 前端入口与 `unsupportedMobile` 非企微手机拦截、客户/影院台账与 `RequirementCustomerFields`（注：`share` 分享前端与 `Sites/` 静态站点**完整保留**） | 移除短信/SMTP/外部客户工单隐私防火墙复杂度 |
| **企业集成与机器人** | 企业微信 OAuth/扫码/通讯录/应用消息/群机器人（含刷新链路与日志里的企微残留）、数字同事助手（`Assistants/` 与 `AgentWriteProof`）及站内对话（`chat/`）、CI Webhook 审批台（`Ci/`）、项目企微告警 | 彻底去除第三方企业网关依赖 |
| **多用户与企业治理** | 用户/组 CRUD、部门同步、工作空间/项目/站点成员授权（`WorkspaceMember`、`WorkspaceGroupGrant`、`WorkspaceInvitation`、`SiteMember`、`SiteGroupGrant`）、所有权移交、账号停用、访问风险评审（`AccessRiskRestrictions`）、批量导出审批与受控密级（`ContentClassification.Restricted`）多通道繁琐逻辑（**单用户知识分享 `/share/{slug}` 与静态站点 `Sites/` 完整保留**） | 消除多租户权限矩阵与组织审批负担 |
| **重型原生与转码依赖** | `DNTCaptcha.Core`、`SkiaSharp.NativeAssets.Linux.NoDependencies`、`Knowledge.Converter`、LibreOffice 容器与 `AssetPreviewWorker` PPTX 自动转码（`.pptx` 改走白名单通用附件下载，`.env.example` 不再提供无效转码开关） | 缩小安装包体积并消除无头图形库故障点 |

## 3. 共存与完全隔离规范

为支持在同一台电脑上与其他工作台共存，`Cairn` 为标识符、传输、锁和存储使用独立命名，并使用自己的默认端口。

| 维度 | Cairn 个人版规范值 |
| --- | --- |
| **应用 / Bundle ID** | `io.cairn.desktop` |
| **桌面应用显示名** | `Cairn` |
| **Tauri 内部资源协议** | `cairn-asset://` |
| **客户端 CLI 可执行名** | `cairn`（Windows：`cairn.exe`，默认回退地址 `http://127.0.0.1:18760`） |
| **无头服务端 CLI 名** | `cairn-server`（Windows：`cairn-server.exe`） |
| **服务端本地控制面 IPC** | Linux / macOS：`cairn-server.sock`；Windows：`\\.\pipe\cairn-server-<instanceId>`（仅校验同 OS 用户） |
| **Deep Link 协议头** | `cairn://`（例如 `cairn://pair?s=...&k=...`） |
| **OS Keyring 服务名与刷新锁** | 桌面端：`cairn-desktop`；CLI：`cairn-cli`（含独立跨进程刷新锁，Windows 与 WSL 各自隔离配置与锁路径） |
| **Host-only Browser Cookies** | 管理工作台：`cairn_session`、`cairn_refresh`、`cairn_csrf`（不设 `Domain`、无 `__Host-` 前缀以兼容显式 LAN HTTP）；<br>受限外部分享与站点会话：`cairn_share`（`Path=/share/<slug>`）、`cairn_site_<siteId>`（主人私有站点会话）、`cairn_public_<siteId>`（访客站点短链会话） |
| **Data Protection 应用名** | `Cairn.Server` |
| **本地数据/配置目录** | macOS：`~/Library/Application Support/Cairn/`；Windows 用户托盘：`%LOCALAPPDATA%\Cairn\`；Windows 系统服务：`%ProgramData%\Cairn\`（独立 ACL）；Linux 用户安装：`$XDG_DATA_HOME/Cairn/`（未设置时为 `~/.local/share/Cairn/`，若只有同一基目录的小写预览版目录有数据，则沿用小写目录）；Linux 系统服务与容器：`/var/lib/cairn/`。参见[打包与平台部署](03-packaging-and-platforms.md)。 |
| **默认监听端口** | `18760`（首次启动端口冲突时自动递增并持久化至 `server.json` 连同 `instanceId`，后续重启优先复用） |
| **OpenIddict Client IDs 与 Scopes** | OAuth Clients：`cairn-desktop`、`cairn-cli`、`cairn-mcp`、`cairn-mcp-token`；Scopes：`cairn.read`、`cairn.write`、`offline_access` |
| **配对目标与撤销模型** | `device_pairing_codes.target_kind`：`desktop`（`cairn-desktop`）/ `cli`（`cairn-cli`）/ `web`（`client_id = NULL`）。设备通过 OpenIddict 授权 ID 撤销，浏览器通过 `WebSession` ID 撤销，两类记录分别列示且互不混用 |
| **默认数据库与角色名** | 数据库 `cairn`；数据库用户 `cairn`；唯一业务主体 `LocalOwner` |
