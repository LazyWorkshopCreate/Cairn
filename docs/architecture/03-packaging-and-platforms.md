# 03 · 跨平台打包、便携 PostgreSQL 与预览/站点/分享隔离方案

## 1. 为何保留 PostgreSQL 18（以及便携运行方式）

经过全仓代码耦合核查，原知识库、静态站点与任务核心深度依赖 PostgreSQL 高级特性（并非仅有在 18 上独占的语法，而是证明保留统一 PG 运行时远胜重写 SQLite 抽象层）：
- `NpgsqlTsVector` 生成列（`to_tsvector('simple', ...)`）与 `pg_trgm` GIN 索引（`gin_trgm_ops` 支撑中文/短词模糊召回）
- 原生 `jsonb` 与数组列（修订扫描、标签、任务事件变更集、分享白名单 `AllowedAssetNodeIds`、统计报表 Spec）
- `FOR UPDATE SKIP LOCKED` 后台增量索引任务领取、PostgreSQL advisory locks（`AgentRuleChainLocks`）与 `SerializableRetry` 乐观并发事务
- 复合外键（`fk_task_references_release_result`）与延迟唯一约束（`ux_analytics_dashboard_cards_position DEFERRABLE INITIALLY DEFERRED`）
- 自定义 `LANGUAGE SQL` 时区截断函数（`public.task_date_trunc_shanghai(text, timestamptz)` 与 `public.task_date_trunc_date(text, date)`）

**决策**：采用 **「单条干净初始迁移 + 内嵌便携式 PostgreSQL 18 运行时」**（Linux 云端 / Docker 部署时直接连内部 `postgres:18` 容器或外部 PG 18）：
- **从 `v0.1.0-rc.1` 升级**：升级前先备份。已发布版本的初始迁移不含任务与需求、附件与任务、附件与需求之间的三条项目级复合外键。启动时通过事务级 advisory lock 串行检查并补齐约束，已有约束保持不变。如果历史数据存在跨项目或悬空引用，校验会中止启动并回滚本次补齐操作，服务端不会自动删除或改写数据。此时应保留原始备份，使用旧版核对并修复引用后再升级。
- **固定 `initdb` 参数与时区资产**：所有平台初始化便携数据库统一执行 `initdb --encoding=UTF8 --locale-provider=libc --locale=C --username=cairn`，确保跨平台排序一致；内嵌 `Asia/Shanghai` 时区数据与 `pg_trgm` 扩展文件；数据目录集中于单一数据根（`pgdata/`、`blobs/`、`keys/`、`downloads/`、`server.json`）。
- **零外部 PG 端口暴露**：
  - macOS / Linux 本机：通过短路径 `0700` 私有目录下的 **Unix Domain Socket** 连接（规避 macOS 104 字节路径长度限制，设置 `listen_addresses=''` 并采用对等本地信任），彻底杜绝本机端口冲突与旁路连接。
  - Windows 本机：在 `127.0.0.1` 自动探测空闲端口启动并仅将临时连接信息交由唯一服务端托管进程持有；`postgres.exe` 由 Windows **Job Object**（`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`）托管。
- **端口持久化与实例身份校验**：首次成功监听后将绑定端口（默认 `18760`）连同唯一 `instanceId` 持久化至 `server.json`，后续重启优先复用已确认端口。未指定 `CAIRN_PORT` 时，最多向上检测 49 个端口；显式指定的端口被占用时启动失败。若因冲突迁移端口，桌面客户端与 CLI 通过 `/v1/auth/config` 核验 `instanceId`，防止按 Origin 分隔的缓存与凭据错位。
- **启动配置**。显式设置 `CAIRN_DB_MODE=Embedded` 时使用内嵌实例，显式设置 `External` 时必须提供 `ConnectionStrings__Main`。未指定模式时，有连接字符串即使用 `External`，否则使用 `Embedded`。内嵌工具依次从 `CAIRN_PG_BIN_DIR`、发布目录的 `postgres/bin`、平台安装目录查找。
- **优雅启停顺序**：退出或重配置时先停止 Kestrel 接收与写/GC 后台任务，排空写入后再执行 `pg_ctl stop -m fast` 确保 WAL 刷盘零损坏。

## 2. 预览、知识分享与静态站点（`Sites`）的隔离承载方案

Cairn 彻底移除上游 `SupportHostPolicy` 与独立 `viewer.*` 容器，将原本强制要求 4 个外部域名的复杂运维简化为 **「工作台单域响应级沙箱 + `/_viewer/pdf/` 独立子路径 + 知识分享无脚本 `srcdoc` 隔离 + `Sites` 双模式自适应承载」**。当单域 Kestrel 同时使用 `HttpOnly` `cairn_session` Cookie 时，所有非工作台内容必须在路由鉴权前置层剥离管理 Cookie，并在 HTTP 响应头层面锁定沙箱边界。

### 2.1 工作台四类服务端响应级预览沙箱

| 响应类别 | 覆盖入口示例 | 强制 HTTP 响应头与隔离行为 |
| --- | --- | --- |
| **1. 原始源码下载/查看** | `FilesController.GetNodeContent` | 返回 `Content-Type: text/plain; charset=utf-8` + `X-Content-Type-Options: nosniff`，禁止浏览器按 HTML 解析执行。 |
| **2. 通用/未知附件下载** | `.pptx`、Office、归档包及所有非白名单二进制 | **严格保留 `FileContentValidator.BannedExtensions` 拒收 `.svg` 及可执行脚本**；强制 `Content-Disposition: attachment` + `Content-Type: application/octet-stream` + `X-Content-Type-Options: nosniff` + `Content-Security-Policy: sandbox; default-src 'none'`。 |
| **3. 已校验图片与音视频** | 知识库内联图片、任务附件图片/音视频预览 | 经魔数签名校验保留规范 MIME、支持 `Range` 断点请求、附加 `X-Content-Type-Options: nosniff` + `Content-Security-Policy: sandbox; default-src 'none'; img-src 'self'; media-src 'self'`。 |
| **4. 不可信交互式 HTML 预览** | 知识文档 HTML 交互预览、历史版本 `RevisionContentController.Content`、任务附件 HTML 预览 `TaskAttachmentsController.Content/Preview` | 仅能凭短期单资源预览票据进入；**HTTP 响应头本身**强制设置 `Content-Security-Policy: sandbox allow-scripts; default-src 'none'; img-src data: blob:; style-src 'unsafe-inline'; script-src 'unsafe-inline'; connect-src 'none'; object-src 'none'; base-uri 'none'; form-action 'none'; frame-ancestors <exact-origin>`（**严禁 `allow-same-origin`**）。即使用户直接复制 URL 在顶层标签页打开，浏览器仍强制将其置于无 Cookie 的 Opaque Origin；若文档需外链 API/资源且无法在无源沙箱运行，前端自动回退至静态 Markdig/HtmlSanitizer 净化预览。 |

### 2.2 可信 PDF.js 壳的独立子路径隔离（`/_viewer/pdf/`）
- **子路径部署（消除覆盖与路径错位）**：`Cairn.Server` 单进程内嵌 `web/dist`（根路径 `/`）与 `viewer/dist`（挂载于 **`/_viewer/pdf/`**），不再需要独立 Nginx 容器。同步修改 `viewer/vite.config.ts` 的 `base: '/_viewer/pdf/'`、`viewer/src/viewer.js` 的 `documentOptions`、PDF worker 与 `/_viewer/pdf/cmaps/` 路径，以及前端 `AssetViewerHost.vue` 的 `viewerUrl`，避免 `web` 与 `viewer` 两个 `index.html` 或 SPA fallback 相互覆盖。
- **构建与发布目录**：在仓库根目录运行 `npm --prefix web ci` 与 `npm --prefix viewer ci`，分别执行 `npm --prefix web run build` 和 `npm --prefix viewer run build`。`dotnet run --project src/Cairn.Server` 会发现仓库内的 `web/dist` 和 `viewer/dist`。`dotnet publish src/Cairn.Server` 将已有的两套产物复制到发布目录的 `wwwroot` 与 `wwwroot/_viewer/pdf`。也可用 `WebDistPath` 和 `ViewerDistPath` 指定独立路径。
- **隔离的 S4 浏览器验收**使用装有 PostgreSQL 18、OpenSSL、ZIP 与 Playwright Chromium 的 Linux 环境，运行 `node scripts/verify_s4_browser.mjs <发布目录>`。脚本自行启动独立数据库和回环服务，并通过本地 HTTPS 反代验证专用站点域名。使用 `--simulate-failure` 可验证创建整库分享后异常退出时仍会回收数据库、服务进程与临时文件。独立安装 Playwright 时，可通过 `PLAYWRIGHT_MODULE` 指定其入口。
- 个人设置提供**局域网开关**，将选择写入数据目录的 `server.json`，重启后应用。开启时监听 `0.0.0.0` 并允许私有网络使用明文 HTTP。由 `CAIRN_BIND_HOST` 或 `CAIRN_ALLOW_LAN_HTTP` 管理时，该开关只显示状态。页面分别显示当前的监听范围与明文 HTTP 状态。
- **字节通道隔离与动态父源**：`viewer` 仅作为可信 PDF 渲染壳（`<iframe sandbox="allow-scripts allow-same-origin">` 允许加载同源 `/_viewer/pdf/` 下的 JS worker 与本地中文字库 `/_viewer/pdf/cmaps/`），父窗口先拉取受权 PDF 字节流并通过一次性 `MessageChannel` 传给子帧，`viewer` 自身绝不访问 Cookie 或业务 API，且始终锁定 `enableScripting: false`、`isEvalSupported: false`；`viewer/src/viewerCore.js:parseAllowedOrigins` 根据服务端受控配置校验 `event.source` 与精确当前 Origin（不再把局域网/公网访客父源错误指向访客自身的 `localhost`）。
- **Tauri 2 桌面客户端**使用 DOMPurify 净化本地 Markdown 渲染结果，在禁用脚本的 `<iframe srcdoc>` 中展示。[本地预览](../../web/src/desktop/preview.ts)按 `style-src 'self'` 加载随包样式，避免依赖内联样式。Linux 的 WebKitGTK 会将内嵌文档交给[导航回调](../../desktop/src-tauri/src/main.rs)，仅在这一平台额外接受精确的 `about:srcdoc` 标记。附加参数、片段、其他 `about:` 地址、`blob:` 及远端网页不在许可范围内。
- **桌面授权与查看器生命周期**由[同步状态](../../web/src/desktop/workspaceAccess.ts)和当前设备授权共同约束。工作台卸载后，[独立 PDF 查看器](../../web/src/AssetViewerHost.vue)仍在读取前后、定时同步、联网状态变化和周期检查时校验空间。确认撤权或离线副本不可用时，取消传输、关闭消息端口并卸载查看器。断网预览使用随包的 `viewer/dist` 与 `cmaps/`，仅读取授权有效的本地缓存。

### 2.3 知识库三级分享（`/share/{slug}`）隔离承载
- **独立前端入口保留**：保留 `web/vite.config.ts` 的 `share` 入口构建包（`web/src/share/`），支持整库树形/面目录切换、子页面面包屑导航、Mermaid、KaTeX 与代码高亮。
- **凭证与路径隔离**：前置中间件在进入 `/share/*` 前剥离工作台管理 Cookie（`cairn_session`、`cairn_refresh`、`cairn_csrf`）与 `Authorization` 头；加密分享经限流验证后签发严格限定 `Path=/share/{slug}` 的 `cairn_share` Cookie。
- **无脚本正文沙箱与版本绑定资产令牌**：
  - 外层分享页面设置 `Cache-Control: no-store`、`Referrer-Policy: no-referrer`、`X-Content-Type-Options: nosniff` 与严格 CSP（`default-src 'none'; script-src 'self'; style-src 'self' 'unsafe-inline'; font-src 'self'; img-src 'self' data: blob:; media-src 'self'; frame-src 'self'; connect-src 'none'; frame-ancestors 'none'`）；
  - 净化后的 Markdown/HTML 正文放入**不带 `allow-scripts`** 的 `<iframe sandbox="allow-same-origin allow-popups allow-popups-to-escape-sandbox allow-downloads" srcdoc="...">`，内嵌用户脚本彻底禁止执行；
  - 分享页内引用图片与媒体使用绑定 `(linkId, pageId, pageRevisionId, assetId, assetRevisionId)` 的 30 分钟时限签名令牌（防止跨版本或未授权资产越权读取）；PDF、`.pptx` 及通用附件一律强制 `Content-Disposition: attachment` + `Content-Security-Policy: sandbox; default-src 'none'`。

### 2.4 静态站点（`Sites`）双模式自适应隔离承载

| 模式 | 适用场景与触发条件 | 隔离机制与能力边界 |
| --- | --- | --- |
| **模式 A：零配置单域沙箱模式** | **未配置 `CAIRN_SITES_BASE_URL`**（本机桌面/回环、家庭局域网 IP、单域名轻量公网部署开箱即用） | 通过主域名 `/s/{siteId}/` 与 `/p/{slug}` 托管站点（不再因未配 `Sites:BaseUrl` 返回 `503`）。路由进入 `/s/*`、`/p/*` 或站点历史预览前自动剥离管理端 Cookie，仅识别限定路径的 `cairn_site_<siteId>` / `cairn_public_<siteId>` 会话；所有站点页面响应下发 `SiteCspPolicy.BuildLegacyApexHeader`（`Content-Security-Policy: sandbox allow-scripts allow-popups allow-popups-to-escape-sandbox; ...`，**始终省略 `allow-same-origin`**）+ `nosniff`，迫使站点 JS 在无 Cookie、无同源存储的 Opaque Origin 中执行（此模式下自动关闭自定义子域名与非沙箱同源能力；本机回环亦可配置 `http://sites.localhost:18760` 使用独立源）。 |
| **模式 B：独立站点域 / 泛子域模式（公网推荐）** | **配置 `CAIRN_SITES_BASE_URL`**（如 `https://sites.example.com`），可选 **`CAIRN_SITES_WILDCARD_ENABLED=true`**（配合泛域名 DNS 与通配符 TLS 证书 `*.sites.example.com`） | 单一 `Cairn.Server` 进程根据 `Host` 头同时承载管理域与站点域；启动期 `ValidateOriginIsolation` 校验 `CAIRN_SITES_BASE_URL` 与 `CAIRN_PUBLIC_BASE_URL` 的 hostname 互不相同。`HostIsolationMiddleware` 在 `sites.*` 及 `*.sites.*` 上仅放行 `/s/*`、`/p/*`、`/_site-host/*` 与 `/robots.txt`，**屏蔽所有 `/v1/*`、`/mcp`、`/pair-web` 与 `/connect/*`（`404`）**。开启 `CAIRN_SITES_WILDCARD_ENABLED=true` 后，每站点独享 `<siteId>.sites.*` 或 `<customSubdomain>.sites.*` 独立 Web Origin，启用非沙箱 `SiteCspPolicy.BuildSubdomainHeader`，完整支持多文件相对路径、WebAssembly、Web Workers、同源存储、`getUserMedia` 与受控外部 `https://` `ScriptOrigins`/`ConnectOrigins`。 |

## 3. 首期三平台安装包、组件选择与公网部署形态

| 平台 | 角色支持 | 安装形态与组件选择 | 账户权限、守护、公网反代与生命周期治理 |
| --- | --- | --- | --- |
| **macOS**<br>(`arm64` + `x64`) | 服务端 / 客户端 / 都选 | **原生 `.pkg` 安装包**（`pkgbuild` + `productbuild` + `distribution.xml`）可选勾选：<br>- `[x] Cairn Server`<br>- `[x] Cairn Desktop`<br>另提供纯客户端 `.dmg`。 | `postinstall` 在提权上下文中显式解析当前控制台登录用户 UID 与家目录（禁止用 `~` 落入 `root`），写入并在 `gui/<uid>` 域加载 `~/Library/LaunchAgents/io.cairn.server.plist`（可选区分登录态 LaunchAgent 与无人登录系统 Daemon）。便携 PG 使用短路径 `0700` Socket 目录；**对内嵌 `.NET` 运行时、便携 PG 二进制/`.dylib`、`.app` 与 `.pkg`/`.dmg` 全部完成 Hardened Runtime 签名、Apple Notarization 与 `stapler`**。 |
| **Windows**<br>(`x64`) | 服务端 / 客户端 / 都选 | **NSIS `.exe` 安装器**：`MUI_PAGE_COMPONENTS` 提供 `完整安装（服务端 + 客户端）`、`仅服务端`、`仅客户端`。 | **严禁用提权管理员或 `LocalSystem` 运行 `postgres.exe`**：<br>1. **默认每用户托盘模式**：以普通登录用户运行，数据目录位于 `%LOCALAPPDATA%\Cairn\`；<br>2. **可选系统服务模式**：创建受限服务账户（如 `NT SERVICE\CairnServer`）并使用独立、严格 ACL 的 `%ProgramData%\Cairn\` 数据目录（分别验证受限身份 `initdb`/启动、Job Object 托底及 `pg_ctl stop -m fast`）。<br>Windows 防火墙私网入站规则随局域网开关动态创建，并在卸载时清理。 |
| **Linux**<br>(`x64` + `arm64`) | 服务端（局域网 & **公网云主机**） | 1. **`.deb` + `.tar.gz` 便携包**：自包含 `.NET 10` + 便携 PG 18（支持 `CAIRN_DB_MODE=External` 连外部 PG）+ `systemd` + `cairn-server` CLI；<br>2. **精简 `compose.yaml` + 公网反代模板（`deploy/`）**：`cairn-server` + `postgres:18` + Caddy/Nginx TLS 示例。 | `systemd` 使用非 root `cairn` 系统用户（或 `systemd --user`），`ExecStop` 严格先停服务端再停便携 PG；`compose.yaml` 中 `postgres:18` 仅挂载内部网络（不暴露宿主机 `5432`）。**公网反代部署**：提供 Caddy / Nginx 模板将 `https://cairn.example.com`（及可选 `https://sites.example.com`、`https://*.sites.example.com`）反代至 `127.0.0.1:18760` 并配置 `CAIRN_KNOWN_PROXIES`，首次安装通过 `cairn-server pair web\|desktop\|cli` 获取配对凭据后访问。 |

### 同机选「都选」的零配置安全配对流程
当用户在同一台 macOS / Windows 电脑上勾选「服务端 + 客户端」完成首次安装后（严格避免背景/系统服务代写用户 OS Keyring）：
1. **服务端初始化**：服务端启动执行数据库迁移、`LocalOwner` 与 `DefaultWorkspaceId` 初始化，生成**仅当前登录 OS 用户可读的短期引导票据**（或经同 OS 用户本地 IPC 按需签发，**绝不在磁盘落盘明文长期令牌**）；
2. **客户端用户态自领**：用户在登录会话打开 `Cairn` 桌面端时，客户端读取无密钥的 `server.json`，通过 `127.0.0.1:<port>/v1/auth/config` 核验 `instanceId`，在同一 OS 用户的本地 Socket 或命名管道领取一分钟有效的一次性票据，再走 `OpenIddict` `pairing_code` 兑换为独立 `cairn-desktop` 引用令牌，由客户端进程自身写入当前用户的 OS Keyring（`cairn-desktop`），成功后原子提交无密钥 `desktop.json`（失败则撤销并回滚）；
3. **不静默重配与进程分离**：客户端收到设备吊销或主动断开时，按 `instanceId` 保存本地阻止自动配对的标记。重启后须手动提供新的配对码。不同 OS 用户运行的服务端也需要手动配对。同时桌面客户端窗口与服务端托盘守护进程互相独立，关闭客户端界面不会误杀仍在后台提供局域网/公网/CLI 服务的 `cairn-server`。


### 部署入口与构建验收

- 服务端和桌面端的 Debian 包共用 [package_linux_deb.sh](../../scripts/package_linux_deb.sh) 生成控制文件版本。已发布的 `0.1.0-rc.1` 保持原值。后续版本必须保留 Debian epoch `1:`，预发布标记前使用 `~`，确保升级顺序为 `0.1.0-rc.1` → `1:0.1.0~rc.2` → `1:0.1.0`。仅包内 `Version` 字段使用此格式，应用版本、文件名与 Git 标签继续使用原版本号。
- Linux 下通过 [package_linux_server.sh](../../scripts/package_linux_server.sh) 打包自包含发布目录，生成 `.tar.gz` 与 `.deb`。用 `--pg-dir /usr/lib/postgresql/18` 将 PostgreSQL 工具、扩展和共享资源随包带上，便携包私有的 `postgres/lib/libpq.so.5` 优先于系统版本。Ubuntu 24.04 构建的包要求 glibc 2.39 或更新版本及同 ABI 的系统库（OpenSSL 3、ICU 74、LDAP、Kerberos、readline、libxml2、libxslt、LZ4、Zstandard、PAM、systemd、NUMA 和 io_uring），完整依赖见同版本 `.deb` 的 `Depends`。系统包安装 [systemd 单元](../../deploy/systemd/cairn-server.service)，首次使用可运行 `sudo systemctl enable --now cairn-server`，再用 `sudo -u cairn cairn-server pair web --data-dir /var/lib/cairn` 为浏览器生成一次性配对链接。系统服务用 `RuntimeDirectory=cairn` 提供权限为 `0700` 的 `/run/cairn` 作为 `TMPDIR`，长数据路径下 PostgreSQL 和本地控制套接字均使用该目录。控制端通过数据目录中的 `cairn-server.sock.path` 查找短路径套接字。服务保留 `ProtectSystem=strict`，备份归档应写到预创建的 `/var/backups/cairn`；若在 `/etc/cairn/server.env` 修改 `CAIRN_DATA_DIR`，须通过 systemd drop-in 增补对应 `ReadWritePaths=`。以当前登录用户运行时，可将便携包解压到 `~/.local/opt/cairn-server`，再安装 [用户单元](../../deploy/systemd/cairn-server-user.service) 到 `~/.config/systemd/user/cairn-server.service` 并运行 `systemctl --user enable --now cairn-server`。用户单元继承 systemd 用户管理器的 `XDG_DATA_HOME`，也可通过 `server.env` 显式设置。默认沿用 `$XDG_DATA_HOME/Cairn`（未设置时为 `~/.local/share/Cairn`），若只有同一基目录的小写预览版目录有数据，则沿用小写目录。
- 公网使用 [Compose 模板](../../deploy/compose.yaml) 时，将 [环境示例](../../deploy/.env.example) 复制为 `deploy/.env`，写入随机十六进制数据库密码和 HTTPS 域名。将严格发布产物放入仓库根目录的 `publish/`，用 `docker build -f deploy/linux/Dockerfile -t cairn-server:local .` 构建镜像，再运行 `docker compose -f deploy/compose.yaml up -d`。在 `deploy/` 目录执行 `docker compose exec cairn-server cairn-server pair web --data-dir /var/lib/cairn` 获取浏览器配对链接。镜像已把服务端目录加入非 root 用户的 `PATH`。PostgreSQL 只接入内部数据库网络，宿主机反代只连接本机的 `127.0.0.1:18760`。可使用 [Caddy 示例](../../deploy/Caddyfile.example) 或 [Nginx 示例](../../deploy/nginx.conf.example)，预先配置站点主域及泛域名 DNS 和证书。Compose 示例的受信代理地址为入口桥接网关，直接运行服务端时用反代实际连接地址。浏览器也可按[单 Owner OIDC 登录配置](02-pairing-auth-and-oidc.md#8-personaloidc-单-owner-登录)接入；反代不得记录 OIDC 回调查询参数。
- [Windows 安装器](../../deploy/windows/cairn-installer.nsi) 默认以当前用户运行托盘服务。托盘在服务端就绪后自动检查有效的局域网监听状态和端口，设置生效或监听端口变化时同步私有网络入站规则。规则需要变更时才请求 UAC 授权。取消授权会显示托盘通知，可从「检查局域网防火墙设置」重新尝试。选装系统服务后，定时任务按服务状态和 `server.json` 同步私有网络防火墙规则，数据库进程由 `NT SERVICE\CairnServer` 启动。
- macOS 的 [组件描述](../../deploy/macos/distribution.xml) 提供服务端和桌面端选择。[postinstall](../../deploy/macos/scripts/postinstall) 在当前控制台登录用户的会话内加载 LaunchAgent。另提供独立桌面 `.dmg`。
- [发布工作流](../../.github/workflows/release.yml) 汇集四个原生 Skill 包，再以 `-p:CairnRequireReleaseAssets=true` 编译各平台服务端。门禁使用 Python 3.11 或更新版本，校验 Vite 工作台和分享入口、PDF.js 的 168 个二进制 CMap 及许可证，以及四个平台 ZIP 的 SHA-256。ZIP 和校验文件随发布目录的 `downloads/` 提供。
- Linux 可用 [verify_s6_runtime.py](../../scripts/verify_s6_runtime.py) 验证冷启动、并发端口分配、重启后的端口迁移、XDG 升级、外部 PostgreSQL 检查以及加密恢复和会话吊销。将发布目录中的 `cairn-server` 路径作为首个参数，用 `--tarball` 和 `--deb` 指定两个发布包，用 `--non18-bin` 指定较早版本的 PostgreSQL 工具目录，用 `--old-libpq` 指定较早的 `libpq.so.5` 所在目录。脚本解包并验证每个发布包在旧版系统库优先可见时仍能正确运行随包提供的数据库工具。Windows 的安装、服务、Job Object 和防火墙，以及 macOS 的安装、LaunchAgent 和公证，仍须在对应原生环境验收。
- 项目主页落地页（`landing/`）通过 [Pages 部署工作流](../../.github/workflows/pages.yml)与[静态页归集脚本](../../.github/scripts/stage-pages-site.sh)部署：私有仓库与 Fork 自动跳过，公开开源仓库（`LazyWorkshopCreate/Cairn`）在 `main` 分支发布或变更落地页时部署至 `https://cairn.lazyworkshop.site/`（一次性 DNS 与仓库设置清单见 [landing/README.md](../../landing/README.md)）。
