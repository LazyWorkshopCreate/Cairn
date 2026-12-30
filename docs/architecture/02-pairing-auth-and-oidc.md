# 02 · 认证模型、一次性配对协议与 OIDC 登录

## 1. 核心安全原则

- **默认拒绝（Default-Deny）与最小放行**：全量业务 API 默认要求已认证 `LocalOwner`，不设任何 `[AllowAnonymous]` 数据读取端点。全局 `FallbackPolicy` 仅显式放行：无数据的 SPA 静态壳与字体资源、`/v1/auth/config`、一次性配对兑换入口、OIDC 登录/回调入口、独立验签的短期预览/媒体票据端点，以及**经前置隔离中间件剥离管理 Cookie 后**的受控知识分享入口（`/share/{slug}`）与静态站点入口（`/p/{slug}`、`/s/{siteId}/`、独立 `sites.*`）。
- **公网部署默认零账密、强制配对准入**：一期即支持将 Cairn 直接部署在公网服务器（通过反向代理 TLS 或 HTTPS 暴露），但管理工作台、`/v1/*` API、桌面端同步、CLI 与 `/mcp` **不设 Cairn 账号密码登录框**。客户端需凭一次性配对凭据换取令牌；浏览器可配对，或在 `PersonalOidc` 模式下经预授权的身份提供方登录。未认证浏览器访问公网管理域名首页 `/` 默认展示零业务数据的 Cairn 欢迎落地页（`/welcome` 在登录前后均常驻可访问，并提供配对/OIDC 入口），访问 `/login` 或受保护工作台深链则展示零业务数据的登录与配对引导页；外部访客仅能访问 `LocalOwner` 主动开启且未过期的 `/share/{slug}` 与公开/短链静态站点，且绝无越权触达管理接口或工作台会话的途径。
- **连接级反代防线先于转发头解析**：在 `UseForwardedHeaders` 执行前记录原始 TCP Socket `RemoteIpAddress` 与监听面标识。凡连接来自 `CAIRN_KNOWN_PROXIES`、进入专门的代理监听端口、或请求带有 `Forwarded` / `X-Forwarded-*` / `X-Real-IP` 头，**一律不视为本机直连回环**（即使前置反代省略了转发头也必须识别为代理流量并强制远端鉴权）。
- **所有远端凭据统一收敛到标准令牌生命周期**：桌面端、CLI、远端浏览器会话、个人 MCP 令牌与 OIDC 均纳入可查询、有期限、支持即时吊销的凭据体系。

## 2. 访问矩阵（`PersonalLocal` 与 `PersonalOidc`）

| 访问来源 | Phase 1：`PersonalLocal`（默认，含公网部署） | 可选：`PersonalOidc` |
| --- | --- | --- |
| **本机回环浏览器** (`127.0.0.1` / `::1`，直连非代理) | 浏览器直达地址栏/书签（`Sec-Fetch-Site: none`）仅返回无数据 SPA 静态壳；壳加载后通过同源引导建立回环 `WebSession`（下发 `cairn_session` + `cairn_csrf`）。所有读写与签码均校验 **`Host` 与实际绑定端口**（`127.0.0.1:<port>`、`localhost:<port>`、`[::1]:<port>`，规范化 `::ffff:127.0.0.1`，拒绝未知 Authority）；全局防伪中间件统一校验可信 `Origin`、`Sec-Fetch-Site: same-origin`（缺失头拒绝）与 `X-CSRF-TOKEN`；下载、Range、媒体、iframe 与 SSE 凭会话 Cookie 或窄用途票据鉴权。多账号共享主机可设 `CAIRN_LOOPBACK_REQUIRE_PAIRING=true` 关闭回环免登 | 默认关闭回环免登（`AllowLocalLoopbackWithoutLogin=false`），可使用 OIDC 或浏览器配对；可显式开启回环恢复按钮，在 IdP 不可用时手动进入工作台 |
| **桌面客户端（本机 / 局域网 / 公网）** | 凭一次性绑定链接兑换得到的 OpenIddict `device` 引用令牌（`cairn-desktop`）访问；同机完整安装由客户端在用户会话内自领受保护本地引导票据完成配对 | 同左（已有配对持续有效并正常续期；新设备在服务端或已登录浏览器签发配对链接） |
| **CLI / Skill（本机 / 局域网 / 公网）** | 凭 Setup 指引与一次性授权密钥（`--code-stdin`）兑换得到的 OpenIddict `device` 引用令牌（`cairn-cli`）访问 | 同左，命令与凭据格式零破坏 |
| **Remote MCP (`/mcp`)** | 仅接受 `cairn-mcp-token`（或 `cairn-mcp`）Bearer 令牌，严格校验 `/mcp` Canonical Resource URI 与 `cairn.read` / `cairn.write` Scope | 同左；任何 `device` 或 `mcp` Bearer 令牌严禁嵌套签发配对码、签发新令牌或修改设备列表 |
| **其他电脑 / 手机浏览器（含公网未配对访问）** | **默认拒绝匿名访问管理工作台与 `/v1/*`**；未配对访问管理域名首页 `/` 默认显示零数据的 Cairn 欢迎落地页（`/welcome` 常驻可访问，顶部与首屏提供配对入口），访问 `/login` 或工作台深链显示「配对此浏览器」引导页（支持粘贴一次性配对链接），需通过服务端或已配对端生成的 `/pair-web#k=...` 确认兑换 Host-only `HttpOnly` `cairn_session` Cookie（公网强制 `Secure`） | 未登录访问 `/`（或 `/welcome`）在零数据欢迎页首屏直接展示「使用 OIDC 登录」与「配对此浏览器」入口（`/login`、深链或 OIDC 回调错误跳转 `/?oidc_error=...` 直接展示引导页），跳转标准 OIDC Authorization Code + PKCE；强绑定唯一 `LocalOwner`，身份不匹配返回 `403`；仍可用一次性链接配对 |
| **外部访客：知识库分享链接（`/share/{slug}`）** | **受控只读**：仅限 `active` 且未过期的分享范围（整库 / 目录或父页含子页 / 单篇及正文白名单资产）；设密链接需经限流 `POST /share/{slug}` 校验密码并签发 `Path=/share/{slug}` 的 `cairn_share` Cookie；前置剥离管理 Cookie，无 `/v1/*` 与 `/mcp` 权限 | 同左，独立于工作台 OIDC 登录 |
| **外部访客：静态站点（`/p/{slug}`、`/s/{siteId}/`、`*.sites.*`）** | **受控只读**：`Private` 站点仅认主人经 `/v1/sites/{siteId}/visit` 换取的 `cairn_site_<siteId>` 会话（外部一律 `404`）；`PublicLinksOnly` 经 `/p/{slug}`（及可选密码校验）签发 `cairn_public_<siteId>` 会话；`Direct Public` 匿名只读。独立站点域彻底屏蔽 `/v1/*`、`/mcp`、`/pair-web`（`404`）；共享域模式剥离管理 Cookie 并强制 `CSP: sandbox` | 同左，独立于工作台 OIDC 登录 |

## 3. 统一一次性配对协议

### 3.1 数据模型：`device_pairing_codes`

| 字段 | 类型与约束 | 说明 |
| --- | --- | --- |
| `id` | `uuid` PK | 配对记录 ID |
| `code_hash` | `varchar(64)` UNIQUE | 256-bit 随机密钥的十六进制 SHA-256 哈希（数据库永不存明文） |
| `target_kind` | `varchar(16)` | `desktop` \| `cli` \| `web` |
| `client_id` | `varchar(64)?` | `desktop` -> `cairn-desktop`；`cli` -> `cairn-cli`；`web` -> `NULL` |
| `suggested_device_name` | `varchar(80)` | 可选默认设备名 |
| `auth_version` | `bigint` | 绑定当前 `LocalOwner.AuthVersion` |
| `created_at` | `timestamptz` | 创建时间 |
| `expires_at` | `timestamptz` | 默认 10 分钟后失效 |
| `consumed_at` | `timestamptz?` | 首次兑换即事务内原子写入，禁止二次消费 |
| `revoked_at` | `timestamptz?` | 主动撤销或过期清理标记 |

### 3.2 签发与单事务原子兑换流程

1. **签发入口（仅限浏览器会话 / 受信任回环 / `cairn-server` 本地 IPC）**：
   - Web API：`POST /v1/auth/pairing-codes`（经全局防伪中间件与 `Host:Port` 校验，严格禁止用 `device` 或 `mcp` Bearer 令牌调用）。
   - 返回明文 `code`（仅此一次，`Cache-Control: no-store`）、`expiresAt` 及按目标拼装好的链接或无密钥指引。
2. **桌面端与 CLI 兑换（OpenIddict 自定义 Grant）**：
   - `DeviceClientRegistration.EnsureAsync` 为 `cairn-desktop` 与 `cairn-cli` 精确登记权限：`gt:urn:cairn:params:oauth:grant-type:pairing_code`、`Permissions.GrantTypes.RefreshToken`、`Permissions.Endpoints.Token` 以及 `cairn.read` / `cairn.write` / `offline_access`（仅在客户端显式申请且目标支持时下发）。
   - `POST /connect/token` 兑换在**单个数据库事务**内执行：
     - 原子抢占：`WHERE code_hash = @hash AND target_kind = @kind AND client_id = @clientId AND auth_version = @ownerAuthVersion AND consumed_at IS NULL AND revoked_at IS NULL AND expires_at > @now`；
     - 同一事务内创建 `OpenIddictAuthorization`（记录 `auth_source = "pairing_code"`、`device_name`、`auth_version`）与令牌主体；若签发失败则回滚事务或立即撤销孤立授权。若网络响应丢失，客户端必须重新申请新配对码，严禁二次兑出旧凭据。
   - **刷新与撤销一致性**：由 `AuthSessionPolicyService.GetAsync` 统一管理 6 小时 `access_token` 与 90 天轮换 `refresh_token`（含并发刷新窄重用窗口）；支持 OpenIddict token/authorization entry 校验、`DeviceTokenClaims.TransformAsync` 对 `LocalOwner.AuthVersion` 的实时复核、`DELETE /v1/auth/devices/current` 注销，以及设置页/CLI 对设备授权 ID 的单设备吊销。
3. **远端浏览器兑换（`target_kind = web`，Fragment + 显式确认 + 整套 Cookie 适配）**：
   - 浏览器配对链接使用 **URL Fragment** 承载密钥：`http(s)://<server>/pair-web#k=<one_time_key>`（Fragment 不会发往服务端或落入反代访问日志，且能彻底避免聊天软件/邮件链接预览器发 `GET`/`HEAD` 误消费）。
   - `GET`/`HEAD /pair-web` 返回 `Cache-Control: no-store`、`Referrer-Policy: no-referrer` 静态确认页；前端从 `location.hash` 提取密钥后立即 `history.replaceState` 擦除地址栏，仅当用户主动点击确认并提交带防伪保护的 `POST /v1/auth/pairing-codes/redeem-web` 时，后端在单个事务内按 `target_kind = 'web'`、`client_id IS NULL` 与 `auth_version` 原子消费配对码，随后调用 `WebSessionIssuer` 签发会话。
   - **整套浏览器 Cookie 策略（含 LAN HTTP 兼容）**：
     - 浏览器侧管理 Cookie（`cairn_session`、`cairn_refresh`、`cairn_csrf`）及受限外链 Cookie（`cairn_share`、`cairn_site_<siteId>`、`cairn_public_<siteId>`）统一为 **Host-only Cookie**（不设置 `Domain`、不使用 `__Host-` 前缀），其中会话/刷新 Cookie 强制 `HttpOnly`、`SameSite=Lax`，`cairn_csrf` 为 `SameSite=Strict`。
     - **公网与 HTTPS（含可信反代 `https` 终止）强制 `Secure=true`**；当且仅当 Owner 显式开启 `CAIRN_ALLOW_LAN_HTTP=true` 且请求确实通过私网明文 HTTP 到达时，管理与站点/分享 Cookie 同步按私网 HTTP 适配 `Secure=false` 并保持有限会话寿命与独立撤销能力，确保首次登录、`refreshWebSession` 静默续期与防伪写操作全链路一致。

   - 同源页面通过 `GET /v1/auth/csrf` 获取防伪令牌，通过 `POST /v1/auth/refresh` 续期，通过 `POST /v1/auth/logout` 主动退出。设备、浏览器会话和 MCP 令牌分别通过 `/v1/auth/devices`、`/v1/auth/web-sessions` 和 `/v1/auth/mcp-tokens` 管理。

## 4. 客户端绑定链接格式

- **Deep Link 格式**：`cairn://pair?s=<url_encoded_server_url>&k=<one_time_key>[&fp=<tls_spki_sha256>]`
- **双通道兼容**：
  1. 已安装客户端时点击链接由系统唤起 `Cairn`（Windows / macOS，冷启动与 `single-instance` 热启动均接管参数并在内存中立即剥离密钥），自动弹出配对确认框显示服务端地址与设备名，确认即完成兑换并进入工作台；
  2. 同一整串链接（或单独填入地址与密钥）也可直接粘贴到客户端首次启动界面或浏览器未配对引导页的「粘贴绑定链接」输入框中解析使用，支持跨设备复制。

## 5. Skill 与 `cairn` CLI 一键接入方案

### 5.1 统一可信地址解析（防 Host 注入）与离线 Skill 包
- 引入统一 **`CanonicalOriginResolver`**：
  1. 优先使用经格式与协议校验的 `CAIRN_PUBLIC_BASE_URL`；
  2. 未配置时仅允许由服务端自身绑定的已验证回环地址或已确认 LAN 监听地址 + 真实端口；
  3. **严禁回退拼接未经校验的请求 `Host` 头**。来自未知远端/反代且未配置 `CAIRN_PUBLIC_BASE_URL` 时，拒绝生成绑定链接或 Setup 指引并提示先设置外部基址；`/agent-setup.md` 仅由服务端动态生成，不在静态前端目录放置同名文件。
- 服务端内置 4 个客户端目标平台的 Skill+CLI ZIP（`skill-windows-x64`、`skill-macos-arm64`、`skill-macos-x64`、`skill-linux-x64`），随服务端安装部署，纯局域网/无外网与公网环境均可通过 `/downloads` 查询版本和 SHA-256，并从 `/downloads/skill-<platform>` 拉取；注：Linux `arm64` 服务端同样可向外分发上述 4 个客户端压缩包，若需在 Linux `arm64` 本机直接运行 CLI 则通过 `cargo` 源码编译或后续扩展第 5 包。

### 5.2 无密钥优先指引、Setup 提示词与防泄漏边界
- `/agent-setup.md` 与 `/downloads/skill-<platform>` 永远不包含任何密钥或令牌。
- Web 设置页默认推荐**「复制无密钥安装指引」+ 单独复制一次性密钥在终端通过 `--code-stdin` 输入**；若用户仍选择「一键生成含一次性密钥的 Agent 提示词」，UI 需明确提示「密钥将被写入 Agent 对话上下文记录，仅建议在受信任本机会话使用」：
  ```text
  请阅读 <CANONICAL_SERVER_URL>/agent-setup.md，按其中的指引安装 cairn Skill 与 CLI，并在配对时提示我通过标准输入提供一次性密钥（cairn auth pair --server <CANONICAL_SERVER_URL> --code-stdin；禁止将密钥写入磁盘文件、命令行参数或日志）。
  ```
- CLI 命令：
  `cairn auth pair --server <URL> (--code-stdin | --code-env <VAR> | --code <KEY>) [--device-name <NAME>]`
  配对成功后先将凭据与 `/v1/auth/config` 返回的实例标识写入 OS Keyring（`cairn-cli`），成功后再将经过用户确认的 `<URL>` 持久化为 `defaultServer`。CLI 在发送设备凭据前核对实例标识。
- **诊断与日志脱敏**：`DiagnosticSanitizer` 补充屏蔽查询参数 `k` 与 `pairing_code`，且 `/v1/auth/pairing-codes*`、`/connect/token`、`/pair-web`、`/share/{slug}`（密码 POST）及 `/p/{slug}`（密码 POST）全链路禁用请求体与敏感查询串诊断采样。

## 6. Linux 无头服务端命令行工具（`cairn-server`）与一致备份恢复

以下无口令示例仅适用于未创建机密库钥槽的普通实例。已准备钥槽或要将旧快照恢复到库部署时，请先阅读[个人机密库使用与恢复](../guides/personal-vault.md)，按要求准备归档口令、独立介质和隔离目标。

```sh
cairn-server pair desktop --url https://cairn.example.com --name "MacBook Pro"
cairn-server pair cli     --url https://cairn.example.com --name "Home-Agent"
cairn-server pair web     --url https://cairn.example.com
cairn-server devices list
cairn-server devices revoke <authorization-or-session-id>
cairn-server backup /path/to/cairn-backup.tar.gz
cairn-server restore /path/to/cairn-backup.tar.gz
```

- **在线 IPC / 离线排他锁模型**：
  - `pair`、`devices`、`backup` 在线时通过受 OS 用户身份校验的本地控制面 IPC（Linux/macOS：`cairn-server.sock`；Windows：`\\.\pipe\cairn-server-<instanceId>`）向唯一运行中的守护进程发送指令（公网 VPS 安装完后即通过 SSH 运行 `cairn-server pair web` 获取首个浏览器一次性配对链接）；若守护进程未运行，提示先启动守护进程（或针对离线维护持数据目录排他文件锁执行），**严禁第二个进程直接挂载或启动同一便携 `pgdata/`**。
- **跨数据库 + Blob + Keys 一致性备份与恢复协议**：
  1. **短暂停写冻结窗口**：守护进程进入备份维护状态，暂停接收新写请求，并排空在途后台写入与清理 Worker（包括索引、附件和票据清理、日志归档、审计重放与模型调用恢复），避免 DB 事务与磁盘文件删除/落盘错位。纯读请求可继续返回，窗口内产生的审计事件在恢复写入后入库；
  2. **一致性快照**：
     - 便携内置 PG（同平台同主版本冷备）：执行 `pg_ctl stop -m fast` 或 `CHECKPOINT` 后拷贝 `pgdata/`；
     - 外部 PG 或跨平台逻辑备份：在冻结窗口执行一致性 `pg_dump -Fc`；
  3. **全仓打包与清单校验**：同一窗口内打包 `blobs/`（含知识库与 `Sites` 静态资产）、`keys/`（含 OpenIddict 签名/加密持久密钥）、脱敏配置与记录各成员 SHA-256 及版本元数据的 `manifest.json`；归档默认设置 `0600` 权限并支持口令加密；
  4. **恢复（`cairn-server restore`）**：必须在服务端完全停机并持有数据目录排他锁时执行，先校验 `manifest.json` 完整性后再替换恢复；跨平台/跨 PG 主版本/外部 PG 自动走 `pg_restore` 逻辑恢复；默认保留 `keys/` 以延续已配对设备与历史签名，并提供 `--revoke-all-sessions`（重置 `keys/` 并递增 `LocalOwner.AuthVersion`）用于迁移或安全应急后强制全部远端重配。

- 备份与还原默认使用 PostgreSQL 逻辑归档。通过 `CAIRN_PG_BIN` 指定 PostgreSQL 18 客户端工具目录，或将工具加入 `PATH`。还原时将 `ConnectionStrings__Main` 指向空数据库，并通过 `--data-dir` 选择空的 Blob 和密钥目录。可通过 `--passphrase-stdin` 或 `--passphrase-env <VAR>` 传入口令。保留既有配对时，继续使用原有的令牌签发源。

- 数据库恢复工具启动后若退出失败或被中断，服务保留已安装的文件和 `.restore-in-progress` 标记并拒绝启动。应先核对目标数据库与已安装文件是否完整对应，再解除标记，或改用新的空数据库和数据目录重新恢复。

## 7. 局域网与公网部署传输安全策略

独立站点与工作台必须使用不同的主机名。工作台可使用站点根域的下级主机名。启用 `CAIRN_SITES_WILDCARD_ENABLED` 时，若工作台主机名是在站点根域前添加一个 DNS 标签形成的，服务会在启动时拒绝该配置。

- **Phase 1 公网部署强制安全基线（开箱即支持 `PersonalLocal` 公网服务器）**：
  1. **公网强制 HTTPS 与 HSTS**：当 `CAIRN_PUBLIC_BASE_URL` 或 `CAIRN_SITES_BASE_URL` 指向公网域名或公网 IP（非回环、非 RFC 1918/CGNAT/已解析 `.local`）时，服务端启动期强制要求 `https://`（配置 `http://` 立即 Fail-fast 拒绝启动），响应头启用 HSTS，全套管理/站点/分享 Cookie 强制 `Secure=true`；桌面客户端与 `cairn` CLI 严格拒绝非私网 `http://` 与跨源降级重定向。
  2. **反向代理边界隔离（`CAIRN_KNOWN_PROXIES`）**：公网通过本机 Caddy / Nginx 或容器网桥反代至 `127.0.0.1:18760` 时，在 `UseForwardedHeaders` 前捕捉原始 Socket 并校验代理列表；所有经反代进入的请求一律禁止回环免登，同时准确还原 `X-Forwarded-Proto: https`。
     - 可用 `CAIRN_PROXY_PORT` 在 `CAIRN_BIND_HOST` 上开设独立反代监听端口。即使代理省略转发头，该端口也不接受回环免登。
  3. **公网防爆破限流与统一 404 防枚举**：对配对兑换（`/connect/token`、`/v1/auth/pairing-codes/redeem-web`）、知识分享解锁（`POST /share/{slug}`）与站点短链解锁（`POST /p/{slug}`）实施严格的 `EnableRateLimiting("auth")` 限流与读取预算；不存在、已暂停、已过期或已禁用的分享与站点链接均返回无差别的 `404`（禁用/错误不泄漏存在性）。
     - 通过 `PUT /v1/sites/{siteId}/public-links/{linkId}/state` 将短链设为 `paused` 或 `active`。暂停期间，短链及已签发的访客会话都无法访问该站点。永久吊销后无法恢复短链。
  4. **公网 Agent CLI / Skill 接入**：远端机器可直接从公网 `https://cairn.example.com/agent-setup.md` 与 `/downloads/skill-<platform>` 安装无密钥 CLI/Skill，再通过主机终端传入一次性配对密钥（`--code-stdin`）接入。
- **局域网与回环私网传输策略**：
  - 允许显式使用 `http://` 访问回环（`127.0.0.1`、`localhost`、`[::1]`）、RFC 1918 私网（`10.0.0.0/8`、`172.16.0.0/12`、`192.168.0.0/16`）、CGNAT/Tailscale（`100.64.0.0/10`）及经解析确认落入私网地址段的 `.local` 主机名；客户端与 CLI 按目标 Origin 记录用户的明确私网同意；浏览器若需在私网 HTTP 下配对须在服务端显式开启 `CAIRN_ALLOW_LAN_HTTP=true`。
- **Phase 2（增强局部直连传输加密）**：
  - 服务端增加可选一键自签 TLS，并将公钥 SHA-256 指纹写入绑定链接的 `fp=` 参数；桌面端与 CLI 采用 TOFU（首次信任 + 指纹固定）校验，防局域网监听且无需折腾系统 CA。

## 8. `PersonalOidc` 单 Owner 登录

默认模式为 `PersonalLocal`。设置 `CAIRN_AUTH_MODE=PersonalOidc` 或 `Auth:Mode=PersonalOidc` 启用 OIDC，前者优先。将下列变量加入服务端环境。Compose 部署使用 [deploy/.env.example](../../deploy/.env.example)。

| 环境变量 | 配置要求 |
| --- | --- |
| `Auth__Oidc__Authority` | IdP 的发行者 URL，须与发现文档的 `issuer` 逐字一致（含末尾斜杠）。公网及局域网使用 HTTPS；仅 `127.0.0.1`、`localhost`、`[::1]` 允许使用 HTTP。 |
| `Auth__Oidc__ClientId` | IdP 中登记的客户端 ID，必填。 |
| `Auth__Oidc__ClientSecret` | 公开客户端留空。机密客户端通过部署环境提供密钥，支持发现声明的 `client_secret_post` 或 `client_secret_basic`。 |
| `Auth__Oidc__Scopes` | 空格分隔，缺省为 `openid profile email`。须包含 `openid`，配置 `OwnerEmail` 时还须包含 `email`。 |
| `Auth__Oidc__OwnerSubject` | 首次绑定允许的精确 `sub`。与 `OwnerEmail` 至少配置一项；同时配置时两项都须匹配。 |
| `Auth__Oidc__OwnerEmail` | 首次绑定允许的邮箱。去掉首尾空白后忽略大小写比较，且 ID Token 必须包含值为 `true`（布尔值或字符串）的 `email_verified`。 |
| `Auth__Oidc__AllowLocalLoopbackWithoutLogin` | 默认为 `false`。设为 `true` 时，仅经校验的本机直连回环浏览器可手动恢复；代理流量和 `CAIRN_LOOPBACK_REQUIRE_PAIRING=true` 始终关闭回环免登。 |

缺少必填项、预授权身份或必需 scope，或发行者 URL 不符合要求，服务端启动即报错。IdP 客户端须启用 Authorization Code 和 PKCE `S256`，并登记 `<管理源>/v1/auth/oidc/callback` 为完整回调 URI。公网部署的管理源由 `CAIRN_PUBLIC_BASE_URL` 指定。若通过反代记录访问日志，须对 `/v1/auth/oidc/*` 隐藏查询、请求与响应凭据，或跳过相关日志。

`/v1/auth/oidc/login` 将随机 `state`、`nonce` 和 PKCE verifier 加密保存在 10 分钟有效的 Host-only `cairn_oidc_tx` Cookie 中。回调清除该 Cookie，校验 `state`，再用 verifier 兑换授权码。发行者发现及 JWKS 随登录读取，拒绝不安全的端点与后端重定向。ID Token 须通过非对称 JWKS 签名、准确的 `iss` 和 `aud`、有效期及 `nonce` 校验。登录及回调响应禁止缓存；Cairn 诊断不采集 OIDC 请求详情。

Cairn 在事务中锁住唯一的 `LocalOwner` 行。首次验证已配置的身份后，将 `(iss, sub)` 与可续期的 `WebSession` 一同提交。后续登录必须与已存的 `iss` 和 `sub` 逐字匹配，邮箱相同无法替换绑定。校验失败返回 `403` 且不会建立会话；浏览器会显示说明和返回入口。退出仅撤销当前 Cairn 浏览器会话并清除 Cookie，身份提供方独立管理自己的会话。

切换模式保留数据库中的 Owner 绑定。浏览器一次性配对、已有 `cairn-desktop`、`cairn-cli` 与 `cairn-mcp-token` 凭据仍独立可用。访客 `/share/{slug}` 及 `Sites` 访问规则继续剥离管理 Cookie。独立站点域对 OIDC 路由返回 `404`。

集成验收使用 PostgreSQL 18 与临时回环 IdP。安装 Playwright Chromium 后，将 `CAIRN_S7_BROWSER_PUBLISH` 设为发布目录内 `cairn-server` 的绝对路径，并运行 `dotnet test --project tests/Cairn.Server.Tests/Cairn.Server.Tests.csproj -c Release --filter FullyQualifiedName~S7PersonalOidcTests`。测试启动发布服务与 IdP，并调用 [Chromium 验收脚本](../../scripts/verify_s7_browser.mjs)。独立安装 Playwright 时可用 `PLAYWRIGHT_MODULE` 指定入口。
