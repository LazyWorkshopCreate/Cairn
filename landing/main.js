(() => {
  'use strict';

  const STORAGE_KEY = 'cairn.landing.lang.v1';

  // Keep in sync with buildDeployAgentPrompt in web/src/landing/landingCopy.ts.
  const AGENT_PROMPT_ZH = `你是我的 Cairn 部署助手。Cairn 是一个单所有者、自托管、本地优先的个人知识库、静态站点发布与任务管理工作台，开源仓库：https://github.com/LazyWorkshopCreate/Cairn 。请按下面三个阶段进行；在我明确授权前，不要执行任何会修改我电脑或服务器的命令。

第一阶段：介绍 Cairn
1. 先阅读仓库的 README.zh-CN.md、docs/architecture/03-packaging-and-platforms.md 和最新发布说明（https://github.com/LazyWorkshopCreate/Cairn/releases）。
2. 用简洁的中文向我介绍：Cairn 是什么；核心能力（知识库与三级分享、静态 HTML 站点、任务与 Story Points、桌面端离线同步、cairn CLI / Skill / MCP Agent 接入）；安全边界（默认拒绝、一次性密钥配对）；以及支持的部署方式。

第二阶段：了解我的需求
1. 一次最多问我 5 个问题，例如：
   - 我主要想用它做什么：个人笔记、文档分享、发布静态站点、任务管理，还是让 AI Agent 读写我的知识库？
   - 部署在哪里：本机（Windows / macOS / Linux）、局域网主机或 NAS，还是公网云服务器？
   - 如果是云服务器：操作系统与架构、是否已有域名和 DNS、是否已安装 Docker、偏好 Caddy 还是 Nginx？
   - 我会用哪些客户端：浏览器、桌面端、手机浏览器、cairn CLI 或 MCP？
   - 对备份或现有 PostgreSQL 有没有要求？
2. 根据我的回答，说明 Cairn 能具体怎样帮到我，然后给出推荐的部署方案、步骤和将要执行的命令清单，等我确认。

第三阶段：经我授权后部署
1. 只有在我明确同意后才开始执行；每个会改动系统的步骤，先说明它的作用。
2. 本机部署：从 GitHub Releases 下载对应平台的安装包和 SHA256SUMS，先校验再安装；默认地址为 http://127.0.0.1:18760 。
3. 云服务器部署：按 docs/architecture/03-packaging-and-platforms.md 选择 .deb / .tar.gz + systemd，或 deploy/ 下的 Docker Compose 模板。公网访问必须经过 HTTPS 反向代理（deploy/Caddyfile.example 或 deploy/nginx.conf.example），正确设置 https:// 开头的 CAIRN_PUBLIC_BASE_URL 和 CAIRN_KNOWN_PROXIES，PostgreSQL 端口不对外暴露。
4. 用 openssl rand -hex 32 生成数据库密码，只写入服务器上的 .env；不要在对话中回显，也不要提交到 Git。
5. 确认服务已正常运行后，把配对命令（例如 cairn-server pair web）交给我在本机或服务器终端亲自运行，由我打开生成的一次性链接完成配对；不要读取、转述或记录配对密钥、令牌和密码。
6. 最后总结：访问地址、数据目录、备份方式（cairn-server backup）、升级方式，以及桌面端、CLI、MCP 等可选的后续接入步骤。`;

  const AGENT_PROMPT_EN = `You are my Cairn setup assistant. Cairn is a single-owner, self-hosted, local-first workspace for personal knowledge, static site publishing, and tasks. Open-source repository: https://github.com/LazyWorkshopCreate/Cairn . Work through the three phases below, and do not run any command that changes my computer or server until I explicitly authorize it.

Phase 1: Introduce Cairn
1. Read the repository README.md, docs/architecture/03-packaging-and-platforms.md, and the latest release notes (https://github.com/LazyWorkshopCreate/Cairn/releases).
2. Briefly explain what Cairn is; its core capabilities (knowledge base with 3-level sharing, static HTML sites, tasks with Story Points, desktop offline sync, and cairn CLI / Skill / MCP agent access); its security model (default-deny access and one-time key pairing); and the supported deployment options.

Phase 2: Understand my needs
1. Ask me at most 5 questions at a time, for example:
   - What do I mainly want it for: personal notes, document sharing, publishing static sites, task management, or letting AI agents read and write my knowledge base?
   - Where should it run: this computer (Windows / macOS / Linux), a LAN host or NAS, or a public cloud server?
   - For a cloud server: OS and CPU architecture, whether I already have a domain and DNS, whether Docker is installed, and whether I prefer Caddy or Nginx?
   - Which clients will I use: browser, desktop app, mobile browser, cairn CLI, or MCP?
   - Do I have backup requirements or an existing PostgreSQL server?
2. Based on my answers, explain how Cairn can help me specifically, then propose a deployment plan with its steps and the exact commands you will run, and wait for my confirmation.

Phase 3: Deploy after I authorize it
1. Start only after I explicitly agree, and explain each system-changing step before running it.
2. Local install: download the package for my platform and SHA256SUMS from GitHub Releases, verify the checksum before installing; the default address is http://127.0.0.1:18760 .
3. Cloud server: follow docs/architecture/03-packaging-and-platforms.md to use the .deb / .tar.gz package with systemd, or the Docker Compose template under deploy/. Public access must go through an HTTPS reverse proxy (deploy/Caddyfile.example or deploy/nginx.conf.example) with an https:// CAIRN_PUBLIC_BASE_URL and a correct CAIRN_KNOWN_PROXIES, and the PostgreSQL port must not be exposed.
4. Generate the database password with openssl rand -hex 32 and write it only to the .env file on the server; never echo it in our conversation or commit it to Git.
5. Once the service is confirmed healthy, hand me the pairing command (for example cairn-server pair web) to run myself in a terminal on that machine, and let me open the one-time link to finish pairing. Never read, repeat, or log pairing keys, tokens, or passwords.
6. Finish with a summary: access URL, data directory, backups (cairn-server backup), upgrades, and optional next steps for the desktop app, CLI, and MCP.`;

  const DICT = {
    zh: {
      __title: 'Cairn — 个人自托管知识库、静态站点与任务工作台',
      __desc: 'Cairn 是一个单所有者、自托管、本地优先的知识库、静态站点发布与任务工作台，支持一次性密钥配对、三级只读分享、桌面 SQLCipher 离线同步与 CLI / MCP AI Agent 接入。',
      skip: '跳到主要内容',
      'brand.home': 'Cairn 首页',
      'nav.label': '主导航',
      'nav.mobileLabel': '移动端导航',
      'nav.openMenu': '展开菜单',
      'nav.closeMenu': '收起菜单',
      'nav.workbench': '工作台',
      'nav.capabilities': '核心能力',
      'nav.security': '安全边界',
      'nav.architecture': '架构与安全',
      'nav.agent': 'AI Agent',
      'nav.deploy': '部署',
      'lang.label': '语言切换',
      'common.copy': '复制',
      'common.copied': '已复制到剪贴板。',
      'common.copyFailed': '无法自动复制，请手动选择上方命令。',
      'hero.eyebrow': '单所有者 · 自托管 · 本地优先',
      'hero.title': '一座只属于你的个人知识、站点与任务工作台',
      'hero.lead': '像山径上的路标石堆一样清晰、稳固。专为唯一所有者打造——将 64 层知识库、受控静态站点发布、任务台账与 CLI / MCP Agent 协作收进你亲自掌控的服务器与设备。',
      'hero.ctaPrimary': '开始自托管',
      'hero.ctaSecondary': '浏览工作台',
      'hero.ctaReleases': '查看版本发布 ↗',
      'hero.metaLabel': '关键特性',
      'hero.meta1': '无账密登录 · 一次性配对',
      'hero.meta2': '桌面 SQLCipher 离线读写',
      'hero.meta3': '.NET 10 · PostgreSQL 18 · Rust',
      'hero.modeLabel': '浏览方式',
      'hero.modeAria': '预览浏览方式',
      'hero.modeTree': 'A · 合并侧栏',
      'hero.modeSummary': 'B · 分栏速览',
      'hero.tabTitle': '溪谷环线 · Cairn',
      'hero.screenTreeAlt': 'Cairn 桌面工作台默认 A 合并侧栏界面，左侧合并搜索、模块导航与文件树，右侧为溪谷环线文档阅读区',
      'hero.screenSummaryAlt': 'Cairn 桌面工作台 B 分栏速览界面，展示同级摘要列表与溪谷环线文档阅读区',
      'workbench.title': '真实工作台，不为演示而简化',
      'workbench.lead': '以下全部为隔离示例数据下的产品实拍界面。A/B 两种知识库浏览方式共享当前文档、草稿、选区、撤销栈与阅读位置，一键切换、本地记忆。',
      'workbench.tablistAria': '工作台视图展示',
      'workbench.tabTree': 'A · 合并侧栏',
      'workbench.tabSummary': 'B · 分栏速览',
      'workbench.tabTasks': '并排与任务',
      'workbench.tabSites': '静态站点',
      'workbench.tabOffline': '桌面离线与分享',
      'workbench.treeAlt': 'Cairn 知识库 A 合并侧栏视图',
      'workbench.treeTitle': '沉静专注的阅读与写作空间',
      'workbench.treeDesc': '首次打开默认使用 A 合并侧栏，把搜索、模块导航、空间切换与 64 层目录树收进一栏，为正文保留最大 796 px 的舒适行宽。',
      'workbench.treePoint1': 'CodeMirror 6 源码编辑、Markdown / Mermaid / KaTeX 渲染',
      'workbench.treePoint2': '历史版本差异对比、只读快照与划词批注定位',
      'workbench.treePoint3': 'Ctrl/⌘ K 全局检索（PostgreSQL simple + pg_trgm）',
      'workbench.summaryAlt': 'Cairn 知识库 B 分栏速览视图',
      'workbench.summaryTitle': '对照同级摘要，零中断切换',
      'workbench.summaryDesc': '在空间名旁切换至 B 分栏速览，即时筛选当前层级或主动加载「全部文件」清单。同名文件显示路径区分，不会逐行拉取正文。',
      'workbench.summaryPoint1': '仅重排导航：0 次自动保存、0 次正文重载、0 条新历史',
      'workbench.summaryPoint2': '保留筛选词、列表滚动位置与当前文档光标选区',
      'workbench.summaryPoint3': '存储受限时本次仍可切换，并明确提示无法记住偏好',
      'workbench.tasksAlt': 'Cairn 任务看板视图与未结任务统计',
      'workbench.splitAlt': 'Cairn 并排编辑草稿与已保存预览',
      'workbench.tasksTitle': '并排写作与两级任务台账',
      'workbench.tasksDesc': '文档与任务彼此打通：从文档直接创建关联任务，在列表、看板、甘特图之间查看同一条任务详情，严格维护「需求 → 子任务」两级结构。',
      'workbench.tasksPoint1': '自定义工作流、Story Points 完成结清与负数冲正',
      'workbench.tasksPoint2': '文档、Git 提交与软件发布台账关联及报表下钻',
      'workbench.tasksPoint3': '并排预览明确标出已保存版本，Ctrl/⌘ S 保存后更新',
      'workbench.sitesAlt': 'Cairn 静态站点版本历史与历史预览界面',
      'workbench.sitesTitle': '静态站点 Sites：发布、预览与一键回滚',
      'workbench.sitesDesc': '上传 HTML 或 ZIP 即可生成版本化站点发布。选中历史版本仅切换隔离预览，不影响线上访客，确认后带 If-Match 原子回滚。',
      'workbench.sitesPoint1': 'Private、/p/{slug} 密码短链、直接公开三种可见性',
      'workbench.sitesPoint2': '零配置同源无源沙箱或独立 *.sites.* 子域双模式',
      'workbench.sitesPoint3': '逐站 SiteCspPolicy、自动安全扫描与站点 Agent 规则',
      'workbench.offlineAlt': 'Cairn Linux 桌面客户端离线编辑并显示待同步 1 项',
      'workbench.shareAlt': 'Cairn 三级只读知识分享页面',
      'workbench.offlineTitle': '断网照常写作，分享始终只读隔离',
      'workbench.offlineDesc': 'Tauri 2 桌面客户端把选定空间加密缓存在本机 SQLCipher 与 Outbox 中；断网修改即时落盘并标出「待同步」，重连后按冲突对比安全合并。',
      'workbench.offlinePoint1': '整库、子树含子页、单篇文档三级 /share/{slug} 外发',
      'workbench.offlinePoint2': '可选访问密码、有效期、暂停、恢复与永久禁用',
      'workbench.offlinePoint3': '分享正文位于无脚本 iframe srcdoc，零管理导航泄露',
      'cap.title': '三块路标石，撑起个人数字工作区',
      'cap.lead': '围绕唯一所有者设计的完整闭环，集齐高效整理、发布与交付所需的全部专业能力。',
      'cap.knowledgeTitle': '知识库与三级分享',
      'cap.knowledgeDesc': '多个人空间、64 层文档树、CodeMirror 6 与 Mermaid / KaTeX、自托管 PDF.js、版本 Diff 与恢复、划词批注，以及确定性本地分块检索。',
      'cap.kTag1': '多空间',
      'cap.kTag2': '三级分享',
      'cap.kTag3': 'PDF.js 沙箱',
      'cap.kTag4': '离线同步',
      'cap.sitesTitle': '静态站点 Sites',
      'cap.sitesDesc': '把报告、原型与个人主页直接打包为 HTML/ZIP 发布。支持历史预览、一键回滚、短链授权码、独立泛子域与每站独立的 CSP 策略。',
      'cap.sTag1': 'ZIP 发布',
      'cap.sTag2': '一键回滚',
      'cap.sTag3': '/p/{slug} 短链',
      'cap.sTag4': '*.sites.*',
      'cap.tasksTitle': '任务、发布与报表',
      'cap.tasksDesc': '多级项目树关联知识库与站点，支持独立任务与需求子任务、自定义工作流、Story Points 结算与冲正、软件发布台账及统计下钻。',
      'cap.tTag1': '列表/看板/甘特',
      'cap.tTag2': 'Story Points',
      'cap.tTag3': '发布台账',
      'cap.tTag4': '统计下钻',
      'sec.title': '默认拒绝，公网部署也守住边界',
      'sec.lead': '哪怕直接放在 HTTPS 反向代理之后面向公网运行，未配对访客也只能看到零数据引导页；管理 Cookie 与访客页面在响应层彻底隔断。',
      'sec.card1Title': '一次性配对 · 无账密表单',
      'sec.card1Desc': '所有数据路由默认鉴权。桌面端走 cairn://pair，远端浏览器通过 URL Fragment /pair-web#k=... 并在显式 POST 确认后换发 HttpOnly 会话；密钥仅以 SHA-256 哈希落库，单事务抢占即失效。可选单 Owner OIDC。',
      'sec.card2Title': '严格代理与回环边界',
      'sec.card2Desc': '在 UseForwardedHeaders 前捕获原始 socket 与代理头，任何代理转发请求都会自动放弃回环免登。全局防伪中间件校验可信 Origin、Sec-Fetch-Site 与 X-CSRF-TOKEN。公网配置强制 https:// 并启用 HSTS。',
      'sec.card3Title': '四类响应级沙箱隔离',
      'sec.card3Desc': '文本与附件强制 nosniff 与 attachment（阻断 .svg 与可执行文件）；PDF 经独立 /_viewer/pdf/ 通过一次性 MessageChannel 传字节；分享页采用无脚本 iframe srcdoc；静态站点在不透明源或独立域运行。',
      'sec.card4Title': '加密离线与密钥保护',
      'sec.card4Desc': '桌面端使用 SQLCipher 加密数据库、加密 Blob 缓存与系统钥匙串（cairn-desktop / cairn-cli）。所有配对页面与日志均屏蔽明文密钥；设备撤销后即时隐藏缓存，同时保留未同步草稿导出通道。',
      'sec.more': '查看架构与安全交互全景',
      'agent.title': '为 AI Agent 与终端原生准备',
      'agent.lead': '内置 4 个客户端平台的离线 Skill + CLI 压缩包、动态 /agent-setup.md 指引与个人具名 Remote MCP 令牌。把规则直接写在空间、项目或站点上，让 Agent 按你的约束工作。',
      'agent.point1': '首选无密钥安装指引 + --code-stdin，避免密钥进入聊天与命令参数',
      'agent.point2': '覆盖 windows-x64、macos-arm64、macos-x64、linux-x64',
      'agent.point3': '支持 cairn.read / cairn.write 最小权限令牌与完整 Sites 工具集',
      'agent.tablistAria': 'Agent 接入示例',
      'agent.tabCli': 'CLI 配对',
      'agent.tabSkill': 'Skill 安装',
      'agent.tabMcp': 'MCP 与站点',
      'agentCli': '# 在服务端通过本地 IPC 签发一次性密钥（仅打印到受控终端）\ncairn-server pair cli --url https://cairn.example.com\n\n# 通过标准输入传递密钥，不写入命令历史或日志\ncairn auth pair --server https://cairn.example.com --code-stdin',
      'agentSkill': '# 让 Agent 先阅读你的实例专属无密钥安装指引\ncurl -fsSL https://cairn.example.com/agent-setup.md\n\n# 或按平台下载内置 CLI + Skill 离线压缩包\n# /downloads/skill-linux-x64\n# /downloads/skill-macos-arm64\n# /downloads/skill-macos-x64\n# /downloads/skill-windows-x64',
      'agentMcp': '# 在「设置 → MCP 令牌」创建具名个人令牌（cairn.read / cairn.write）\n# Remote MCP 端点：\nhttps://cairn.example.com/mcp\n\n# 或直接用 CLI 发布静态站点版本\ncairn sites publish <site-id> ./dist',
      'deploy.title': '装在手边桌面，或托管在你自己的服务器',
      'deploy.lead': '单二进制服务端 + PostgreSQL 18，内嵌工作台前端与 PDF.js 查看器。无论局域网主机、NAS 还是公网云主机都能独立运行。',
      'deploy.deskTitle': '桌面客户端',
      'deploy.deskSub': 'macOS · Windows · Linux',
      'deploy.deskDesc': 'Tauri 2 原生壳（io.cairn.desktop），支持按需选择「仅客户端」「仅服务端」或完整安装，内置 SQLCipher 加密离线引擎与待同步冲突管理。',
      'deploy.serverTitle': '自托管服务端',
      'deploy.serverSub': 'Docker Compose · Linux systemd',
      'deploy.serverDesc': '配套 Caddy 与 Nginx TLS 反代模板。通过 cairn-server 本地 IPC 无头签发配对密钥，以及执行一致性 backup / restore 加密备份与恢复。',
      'deploy.webTitle': '远程浏览器与移动端',
      'deploy.webSub': '320 px — 1440 px+',
      'deploy.webDesc': '通过 /pair-web#k=... 一次性配对接入，手机提供单列导航、底部四项切换与 44 px 触控热区，软键盘弹起时仍稳固保持主要操作可达。',
      'deploy.quickTitle': '快速开始（Docker Compose）',
      'deploy.agentQuickTitle': '快速开始（交给 AI Agent）',
      'deploy.agentQuickLead': '复制下方提示词发给你常用的 AI Coding Agent：它会先介绍 Cairn，再问你几个问题，结合你的需求说明 Cairn 能怎样帮你，并在你授权后部署到本机或云服务器。',
      deployAgentPrompt: AGENT_PROMPT_ZH,
      'footer.tagline': '把分散的笔记、站点与待办，叠成只属于你的路标。',
      'footer.releases': '版本发布 ↗',
    },
    en: {
      __title: 'Cairn — Personal Self-Hosted Knowledge, Sites & Task Workspace',
      __desc: 'A single-owner, self-hosted, local-first workspace for knowledge, static sites, and tasks — secured by one-time pairing, three-level read-only sharing, encrypted SQLCipher offline sync, and CLI / MCP Agent tooling.',
      skip: 'Skip to main content',
      'brand.home': 'Cairn home',
      'nav.label': 'Primary navigation',
      'nav.mobileLabel': 'Mobile navigation',
      'nav.openMenu': 'Open menu',
      'nav.closeMenu': 'Close menu',
      'nav.workbench': 'Workbench',
      'nav.capabilities': 'Capabilities',
      'nav.security': 'Security',
      'nav.architecture': 'Architecture',
      'nav.agent': 'AI Agent',
      'nav.deploy': 'Deploy',
      'lang.label': 'Language switcher',
      'common.copy': 'Copy',
      'common.copied': 'Copied to clipboard.',
      'common.copyFailed': 'Copy unavailable. Select the commands above manually.',
      'hero.eyebrow': 'Single-owner · Self-hosted · Local-first',
      'hero.title': 'A personal workspace for your knowledge, sites, and tasks',
      'hero.lead': 'Clear and steady like trail-side stacked stones. Built for a single owner — bring a 64-level knowledge base, isolated static site hosting, task ledgers, and CLI / MCP Agent workflows onto servers and devices you control.',
      'hero.ctaPrimary': 'Self-host Cairn',
      'hero.ctaSecondary': 'Explore Workbench',
      'hero.ctaReleases': 'View Releases ↗',
      'hero.metaLabel': 'Key traits',
      'hero.meta1': 'Zero password forms · One-time pairing',
      'hero.meta2': 'SQLCipher offline desktop sync',
      'hero.meta3': '.NET 10 · PostgreSQL 18 · Rust',
      'hero.modeLabel': 'Browse mode',
      'hero.modeAria': 'Preview browse mode',
      'hero.modeTree': 'A · Combined Rail',
      'hero.modeSummary': 'B · Split Summary',
      'hero.tabTitle': 'Valley Loop · Cairn',
      'hero.screenTreeAlt': 'Cairn desktop workbench in default Mode A combined sidebar showing search, module nav, file tree, and reading pane',
      'hero.screenSummaryAlt': 'Cairn desktop workbench in Mode B split summary showing sibling summaries alongside the reading pane',
      'workbench.title': 'The real workbench, built for daily work',
      'workbench.lead': 'Every screenshot comes from the running app with isolated sample data. Modes A and B share the open document, draft, selection, undo stack, and scroll position — remembered locally per device.',
      'workbench.tablistAria': 'Workbench views',
      'workbench.tabTree': 'A · Combined Rail',
      'workbench.tabSummary': 'B · Split Summary',
      'workbench.tabTasks': 'Split & Tasks',
      'workbench.tabSites': 'Static Sites',
      'workbench.tabOffline': 'Offline & Share',
      'workbench.treeAlt': 'Cairn Knowledge Mode A combined sidebar view',
      'workbench.treeTitle': 'Calm reading and writing room',
      'workbench.treeDesc': 'Default Mode A unifies search, module navigation, workspace switching, and the 64-level tree into one rail, keeping a comfortable 796 px reading measure.',
      'workbench.treePoint1': 'CodeMirror 6 editing with Markdown, Mermaid, and KaTeX rendering',
      'workbench.treePoint2': 'Revision diffs, read-only snapshots, and inline text annotations',
      'workbench.treePoint3': 'Ctrl/⌘ K unified search (PostgreSQL simple + pg_trgm)',
      'workbench.summaryAlt': 'Cairn Knowledge Mode B split summary view',
      'workbench.summaryTitle': 'Scan sibling summaries without losing place',
      'workbench.summaryDesc': 'Switch to Mode B beside the workspace name to filter the current folder or load the opt-in All Files manifest. Duplicate filenames show paths without fetching document bodies.',
      'workbench.summaryPoint1': 'Navigation-only switch: 0 saves, 0 reloads, 0 new revisions',
      'workbench.summaryPoint2': 'Preserves active filter, scroll position, and editor selection',
      'workbench.summaryPoint3': 'Works even when storage is blocked, with a clear session notice',
      'workbench.tasksAlt': 'Cairn Tasks board view with open task counters',
      'workbench.splitAlt': 'Cairn side-by-side draft editor and saved preview',
      'workbench.tasksTitle': 'Side-by-side drafts and two-level task ledger',
      'workbench.tasksDesc': 'Connect documents straight to tasks: view the exact same item across list, board, and Gantt views under a strict Requirement → Task hierarchy.',
      'workbench.tasksPoint1': 'Custom workflows, Story Points settlement, and negative reversals',
      'workbench.tasksPoint2': 'Document, Git, and software release references with drill-down analytics',
      'workbench.tasksPoint3': 'Split preview clearly reflects the last saved version on Ctrl/⌘ S',
      'workbench.sitesAlt': 'Cairn Static Sites release history and historical preview',
      'workbench.sitesTitle': 'Static Sites: versioned publishing and rollback',
      'workbench.sitesDesc': 'Upload HTML or ZIP archives into versioned releases. Selecting an older version previews it in isolation without touching live traffic; rollback uses atomic If-Match guards.',
      'workbench.sitesPoint1': 'Private, /p/{slug} passcode short-links, and Direct Public modes',
      'workbench.sitesPoint2': 'Dual isolation: same-origin opaque sandbox or dedicated *.sites.* hosts',
      'workbench.sitesPoint3': 'Per-site SiteCspPolicy, security scans, and site-scoped Agent rules',
      'workbench.offlineAlt': 'Cairn Linux desktop client editing offline with 1 pending sync item',
      'workbench.shareAlt': 'Cairn read-only three-level knowledge share view',
      'workbench.offlineTitle': 'Write offline, share safely read-only',
      'workbench.offlineDesc': 'The Tauri 2 desktop client caches selected workspaces in encrypted SQLCipher storage and an Outbox. Offline edits persist locally and reconcile conflicts safely on reconnect.',
      'workbench.offlinePoint1': 'Three-level /share/{slug}: workspace, subtree, or single page',
      'workbench.offlinePoint2': 'Optional passcodes, expiration TTLs, pause, resume, and disable',
      'workbench.offlinePoint3': 'Scriptless iframe srcdoc rendering with zero owner navigation leaked',
      'cap.title': 'Three stacked pillars for a personal workspace',
      'cap.lead': 'Purpose-built around a single owner, uniting the full publishing, organizing, and delivery toolkit.',
      'cap.knowledgeTitle': 'Knowledge & 3-Level Sharing',
      'cap.knowledgeDesc': 'Multi-workspace 64-level trees, CodeMirror 6 with Mermaid / KaTeX, self-hosted PDF.js, revision diff & restore, inline annotations, and deterministic local chunk indexing.',
      'cap.kTag1': 'Multi-workspace',
      'cap.kTag2': '3-level share',
      'cap.kTag3': 'PDF.js sandbox',
      'cap.kTag4': 'Offline sync',
      'cap.sitesTitle': 'Static Sites',
      'cap.sitesDesc': 'Publish reports, prototypes, and personal pages as HTML/ZIP bundles with history preview, one-click rollback, passcode short-links, wildcard subdomains, and per-site CSP.',
      'cap.sTag1': 'ZIP publish',
      'cap.sTag2': 'Rollback',
      'cap.sTag3': '/p/{slug} links',
      'cap.sTag4': '*.sites.*',
      'cap.tasksTitle': 'Tasks, Releases & Analytics',
      'cap.tasksDesc': 'Hierarchical projects linked to workspaces and sites, standalone & requirement-child tasks, custom workflows, Story Points with reversals, release ledgers, and drill-down reports.',
      'cap.tTag1': 'List / Board / Gantt',
      'cap.tTag2': 'Story Points',
      'cap.tTag3': 'Release ledger',
      'cap.tTag4': 'Drill-down',
      'sec.title': 'Default-deny, even on the public internet',
      'sec.lead': 'Deploy behind an HTTPS reverse proxy without exposing data. Unpaired visitors see only a zero-data pairing guide, and management cookies are stripped from guest surfaces.',
      'sec.card1Title': 'One-time pairing · No password form',
      'sec.card1Desc': 'Every data route is default-deny. Desktop uses cairn://pair; remote browsers redeem /pair-web#k=... fragments via explicit POST into HttpOnly cookies. Keys store only SHA-256 hashes and burn atomically. Optional single-owner OIDC.',
      'sec.card2Title': 'Proxy & loopback boundaries',
      'sec.card2Desc': 'Raw socket IP and forwarding headers are captured before UseForwardedHeaders, so proxied traffic forfeits loopback trust. Global antiforgery checks Origin, Sec-Fetch-Site, and X-CSRF-TOKEN. Public hosts enforce HTTPS and HSTS.',
      'sec.card3Title': 'Four-layer response sandboxing',
      'sec.card3Desc': 'Attachments enforce nosniff and attachment headers (blocking .svg and executables). PDFs stream via one-time MessageChannel into /_viewer/pdf/. Shares use scriptless iframe srcdoc; Sites run in opaque origins or separate hosts.',
      'sec.card4Title': 'Encrypted offline & secret hygiene',
      'sec.card4Desc': 'Desktop persists data in SQLCipher, encrypted blobs, and OS keyrings (cairn-desktop / cairn-cli). Pairing logs redact secrets; revoking a device hides cached content immediately while keeping unsynced draft export available.',
      'sec.more': 'Explore the architecture & security atlas',
      'agent.title': 'Built for AI Agents and the terminal',
      'agent.lead': 'Ships offline Skill + CLI ZIPs for four platforms, dynamic /agent-setup.md instructions, and scoped personal MCP tokens. Attach Markdown rules directly to workspaces, projects, or sites.',
      'agent.point1': 'Keyless setup guide + --code-stdin keeps secrets out of chat logs and argv',
      'agent.point2': 'Bundled for windows-x64, macos-arm64, macos-x64, and linux-x64',
      'agent.point3': 'Least-privilege cairn.read / cairn.write tokens plus full SiteTools',
      'agent.tablistAria': 'Agent setup examples',
      'agent.tabCli': 'CLI Pairing',
      'agent.tabSkill': 'Skill Setup',
      'agent.tabMcp': 'MCP & Sites',
      'agentCli': '# Issue a one-time key over local IPC on your server terminal\ncairn-server pair cli --url https://cairn.example.com\n\n# Pass the key via stdin so it stays out of shell history and logs\ncairn auth pair --server https://cairn.example.com --code-stdin',
      'agentSkill': '# Point your Agent to the instance-specific keyless setup guide\ncurl -fsSL https://cairn.example.com/agent-setup.md\n\n# Or download the bundled CLI + Skill ZIP for your platform\n# /downloads/skill-linux-x64\n# /downloads/skill-macos-arm64\n# /downloads/skill-macos-x64\n# /downloads/skill-windows-x64',
      'agentMcp': '# Create a named token in Settings → MCP Tokens (cairn.read / cairn.write)\n# Remote MCP endpoint:\nhttps://cairn.example.com/mcp\n\n# Or publish a static site release straight from the CLI\ncairn sites publish <site-id> ./dist',
      'deploy.title': 'Run on your desktop or host on your own server',
      'deploy.lead': 'A single-binary server paired with PostgreSQL 18, embedding both the web workbench and PDF.js viewer — ready for a laptop, LAN box, NAS, or cloud VPS.',
      'deploy.deskTitle': 'Desktop Client',
      'deploy.deskSub': 'macOS · Windows · Linux',
      'deploy.deskDesc': 'Native Tauri 2 shell (io.cairn.desktop) supporting client-only, server-only, or full local installs with SQLCipher offline sync and conflict recovery.',
      'deploy.serverTitle': 'Self-Hosted Server',
      'deploy.serverSub': 'Docker Compose · Linux systemd',
      'deploy.serverDesc': 'Includes Caddy and Nginx TLS templates. Issue pairing keys and run consistent encrypted backup / restore via the local cairn-server IPC socket.',
      'deploy.webTitle': 'Remote Browser & Mobile',
      'deploy.webSub': '320 px — 1440 px+',
      'deploy.webDesc': 'Redeem /pair-web#k=... links to connect any browser. Phones get single-column navigation, a four-tab bottom bar, and 44 px tap targets with keyboard-safe actions.',
      'deploy.quickTitle': 'Quick start (Docker Compose)',
      'deploy.agentQuickTitle': 'Quick start (with an AI Agent)',
      'deploy.agentQuickLead': 'Copy this prompt into your AI coding agent. It introduces Cairn, asks a few questions to show how Cairn fits your needs, and deploys it to your computer or a cloud server once you authorize it.',
      deployAgentPrompt: AGENT_PROMPT_EN,
      'footer.tagline': 'Stack your scattered notes, sites, and tasks into a trail of your own.',
      'footer.releases': 'Releases ↗',
    },
  };

  let currentLang = 'zh';
  let currentHeroMode = 'tree';

  function readSavedLang() {
    try {
      const value = localStorage.getItem(STORAGE_KEY);
      if (value === 'zh' || value === 'en') return value;
    } catch { /* sandboxed opaque origins may deny storage */ }
    return 'zh';
  }

  function saveLang(lang) {
    try { localStorage.setItem(STORAGE_KEY, lang); } catch { /* ignore */ }
  }

  function updateHeroImage() {
    const img = document.getElementById('hero-screen');
    if (!img) return;
    const isSummary = currentHeroMode === 'summary';
    img.src = isSummary ? 'assets/screens/web-summary.png' : 'assets/screens/web-tree.png';
    img.alt = DICT[currentLang][isSummary ? 'hero.screenSummaryAlt' : 'hero.screenTreeAlt'];
    document.querySelectorAll('[data-hero-mode]').forEach(btn => {
      const active = btn.getAttribute('data-hero-mode') === currentHeroMode;
      btn.classList.toggle('is-active', active);
      btn.setAttribute('aria-pressed', active ? 'true' : 'false');
    });
  }

  function applyLang(lang) {
    currentLang = lang === 'en' ? 'en' : 'zh';
    const table = DICT[currentLang];
    document.documentElement.lang = currentLang === 'en' ? 'en' : 'zh-CN';
    document.title = table.__title;
    const metaDesc = document.querySelector('meta[name="description"]');
    if (metaDesc) metaDesc.setAttribute('content', table.__desc);

    document.querySelectorAll('[data-i18n]').forEach(el => {
      const key = el.getAttribute('data-i18n');
      if (key && Object.hasOwn(table, key)) el.textContent = table[key];
    });
    document.querySelectorAll('[data-i18n-aria]').forEach(el => {
      const key = el.getAttribute('data-i18n-aria');
      if (key && Object.hasOwn(table, key)) el.setAttribute('aria-label', table[key]);
    });
    document.querySelectorAll('[data-i18n-alt]').forEach(el => {
      const key = el.getAttribute('data-i18n-alt');
      if (key && Object.hasOwn(table, key)) el.setAttribute('alt', table[key]);
    });
    document.querySelectorAll('[data-i18n-code]').forEach(el => {
      const key = el.getAttribute('data-i18n-code');
      if (key && Object.hasOwn(table, key)) el.textContent = table[key];
    });

    document.querySelectorAll('.lang-btn').forEach(btn => {
      btn.setAttribute('aria-pressed', btn.getAttribute('data-lang') === currentLang ? 'true' : 'false');
    });
    const toggle = document.querySelector('.menu-toggle');
    if (toggle) {
      const expanded = toggle.getAttribute('aria-expanded') === 'true';
      toggle.setAttribute('aria-label', table[expanded ? 'nav.closeMenu' : 'nav.openMenu']);
    }
    updateHeroImage();
    document.querySelectorAll('.copy-status').forEach(el => { el.textContent = ''; });
  }

  function initTablist(container) {
    const tabs = Array.from(container.querySelectorAll('[role="tab"]'));
    if (!tabs.length) return;

    function activate(target, focus = false) {
      tabs.forEach(tab => {
        const selected = tab === target;
        tab.setAttribute('aria-selected', selected ? 'true' : 'false');
        tab.setAttribute('tabindex', selected ? '0' : '-1');
        const panelId = tab.getAttribute('aria-controls');
        if (panelId) {
          const panel = document.getElementById(panelId);
          if (panel) panel.hidden = !selected;
        }
      });
      if (focus) target.focus();
    }

    tabs.forEach(tab => {
      tab.addEventListener('click', () => activate(tab, false));
    });

    container.addEventListener('keydown', event => {
      const current = document.activeElement;
      const index = tabs.indexOf(current);
      if (index < 0) return;
      let next = -1;
      if (event.key === 'ArrowRight') next = (index + 1) % tabs.length;
      else if (event.key === 'ArrowLeft') next = (index - 1 + tabs.length) % tabs.length;
      else if (event.key === 'Home') next = 0;
      else if (event.key === 'End') next = tabs.length - 1;
      else return;
      event.preventDefault();
      activate(tabs[next], true);
    });
  }

  async function copyText(text) {
    if (navigator.clipboard && window.isSecureContext) {
      await navigator.clipboard.writeText(text);
      return;
    }
    const helper = document.createElement('textarea');
    helper.value = text;
    helper.setAttribute('readonly', '');
    helper.className = 'copy-helper';
    document.body.appendChild(helper);
    helper.select();
    const ok = document.execCommand('copy');
    helper.remove();
    if (!ok) throw new Error('copy failed');
  }

  function initCopyButtons() {
    document.querySelectorAll('[data-copy-target]').forEach(btn => {
      btn.addEventListener('click', async () => {
        const target = btn.getAttribute('data-copy-target');
        let text = '';
        let statusEl = null;
        if (target === 'agent') {
          const panel = document.querySelector('#agent [role="tabpanel"]:not([hidden]) code');
          text = panel ? panel.textContent || '' : '';
          statusEl = document.getElementById('agent-copy-status');
        } else if (target === 'deploy') {
          const code = document.getElementById('deploy-code');
          text = code ? code.textContent || '' : '';
          statusEl = document.getElementById('deploy-copy-status');
        } else if (target === 'deploy-agent') {
          const code = document.getElementById('deploy-agent-code');
          text = code ? code.textContent || '' : '';
          statusEl = document.getElementById('deploy-agent-copy-status');
        }
        if (!text || !statusEl) return;
        try {
          await copyText(text);
          statusEl.textContent = DICT[currentLang]['common.copied'];
        } catch {
          statusEl.textContent = DICT[currentLang]['common.copyFailed'];
        }
      });
    });
  }

  function initMobileMenu() {
    const toggle = document.querySelector('.menu-toggle');
    const drawer = document.getElementById('mobile-nav');
    if (!toggle || !drawer) return;

    function setOpen(open, restoreFocus = false) {
      toggle.setAttribute('aria-expanded', open ? 'true' : 'false');
      toggle.setAttribute('aria-label', DICT[currentLang][open ? 'nav.closeMenu' : 'nav.openMenu']);
      drawer.hidden = !open;
      if (!open && restoreFocus) toggle.focus();
    }

    toggle.addEventListener('click', () => {
      setOpen(toggle.getAttribute('aria-expanded') !== 'true');
    });
    drawer.querySelectorAll('a').forEach(link => {
      link.addEventListener('click', () => setOpen(false));
    });
    document.addEventListener('keydown', event => {
      if (event.key === 'Escape' && toggle.getAttribute('aria-expanded') === 'true') {
        setOpen(false, true);
      }
    });
  }

  function init() {
    document.querySelectorAll('.lang-btn').forEach(btn => {
      btn.addEventListener('click', () => {
        const lang = btn.getAttribute('data-lang') === 'en' ? 'en' : 'zh';
        saveLang(lang);
        applyLang(lang);
      });
    });
    document.querySelectorAll('[data-hero-mode]').forEach(btn => {
      btn.addEventListener('click', () => {
        currentHeroMode = btn.getAttribute('data-hero-mode') === 'summary' ? 'summary' : 'tree';
        updateHeroImage();
      });
    });
    document.querySelectorAll('[role="tablist"]').forEach(initTablist);
    initCopyButtons();
    initMobileMenu();
    applyLang(readSavedLang());
  }

  if (document.readyState === 'loading') {
    document.addEventListener('DOMContentLoaded', init);
  } else {
    init();
  }
})();
