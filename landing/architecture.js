(() => {
  'use strict';

  const STORAGE_KEY = 'cairn.landing.lang.v1';

  const ICON_PATHS = {
    shieldCheck: '<path d="M12 3 4.5 6v5.2c0 4.4 3 8.3 7.5 9.8 4.5-1.5 7.5-5.4 7.5-9.8V6L12 3Z"/><path d="m8.7 12.2 2.2 2.2 4.4-4.6"/>',
    key: '<circle cx="8" cy="15" r="4"/><path d="m10.85 12.15 7.4-7.4M16.5 6.5l2.2 2.2M14.2 8.8l2.2 2.2"/>',
    lock: '<rect x="4" y="10" width="16" height="10" rx="2.5"/><path d="M8 10V7a4 4 0 0 1 8 0v3"/><path d="M12 14v2"/>',
    alert: '<path d="M12 4 2.8 19.5h18.4L12 4Z"/><path d="M12 9.5v4.5M12 17h.01"/>',
    info: '<circle cx="12" cy="12" r="8.5"/><path d="M12 11v5M12 7.5h.01"/>',
    ban: '<circle cx="12" cy="12" r="8.5"/><path d="m6 18 12-12"/>',
    check: '<path d="m5 12.5 4.5 4.5L19 6.5"/>',
    layers: '<path d="m12 3 9 5-9 5-9-5 9-5Z"/><path d="m3 12 9 5 9-5M3 16l9 5 9-5"/>'
  };

  const BADGE_ICONS = {
    ok: 'shieldCheck',
    gate: 'key',
    warn: 'alert',
    off: 'ban',
    info: 'info'
  };

  function iconSvg(name) {
    const path = ICON_PATHS[name] || ICON_PATHS.info;
    return '<svg viewBox="0 0 24 24" width="24" height="24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">' + path + '</svg>';
  }

  const I18N = {
    zh: {
      __title: 'Cairn — 单所有者架构与安全边界全景',
      __desc: 'Cairn 单所有者架构与安全边界交互全景：四域安全拓扑、部署形态与隔离策略模拟器、请求安全闸门步进演练。',
      skip: '跳到主要内容',
      'brand.home': 'Cairn 首页',
      'nav.label': '主导航',
      'nav.mobileLabel': '移动端导航',
      'nav.openMenu': '展开菜单',
      'nav.closeMenu': '收起菜单',
      'nav.topology': '安全拓扑',
      'nav.simulator': '隔离模拟器',
      'nav.pipeline': '请求闸门',
      'nav.home': '返回首页',
      'lang.label': '语言切换',

      'hero.kicker': 'CAIRN ARCHITECTURE · 单所有者安全模型',
      'hero.titleA': '一个所有者，',
      'hero.titleB': '四条边界。',
      'hero.lead': 'Cairn 以无密码表单的默认拒绝边界运行：它把唯一所有者 LocalOwner、一次性 SHA-256 配对与响应级隔离收进同一套信任模型，四个信任域各走一条合法路径，访客与 Agent 只能看到被明确允许的那一页。',
      'hero.ctaTopology': '检视安全拓扑',
      'hero.ctaSimulator': '打开部署模拟器',
      'hero.ctaPipeline': '直接演练请求闸门',
      'hero.metaLabel': '核心边界',
      'hero.meta1': '无账密登录表单',
      'hero.meta2': '一次性 SHA-256 配对',
      'hero.meta3': '响应级沙箱隔离',
      'hero.figureBadge': '单所有者 · 默认拒绝',
      'hero.svgTitle': 'Cairn 单所有者四域边界示意',
      'hero.svgDesc': '中心为 LocalOwner 与 Cairn 核心，四周是本机回环、公网配对、受限访客与离线客户端四个安全域。',
      'hero.ownerCaption': '唯一业务主体 · 单所有者工作台',
      'hero.pillLoopback': '本机直连工作台',
      'hero.pillPublic': '公网配对入口',
      'hero.pillVisitor': '受限只读访客',
      'hero.pillClients': '离线与 AI Agent',
      'hero.figCaption': '四域围绕单一核心，任何路径都先经过边界闸门。',
      'pillars.aria': '三条架构支柱',
      'pillar.one.title': '单所有者',
      'pillar.one.desc': '唯一 LocalOwner 与单一业务主体，数据模型与界面专为个人自托管设计；所有数据路由默认拒绝鉴权。',
      'pillar.two.title': '无账密配对',
      'pillar.two.desc': '没有密码登录表单。桌面端走 cairn://pair，浏览器通过 /pair-web#k=... 在显式 POST 后换取 HttpOnly 会话；密钥仅存 SHA-256 哈希并单事务认领。',
      'pillar.three.title': '响应级隔离',
      'pillar.three.desc': '访客入口先剥离管理 Cookie 与 Authorization；分享正文位于无脚本 iframe srcdoc，静态站点在独立域或不含 allow-same-origin 的 CSP 沙箱运行。',

      'topo.kicker': 'BOUNDARY ATLAS · 四域安全拓扑',
      'topo.title': '每个入口，只留一条合法路径',
      'topo.lead': '点击拓扑中的任意节点，或用键盘聚焦节点、选择下方区域按钮，检视该信任域的认证凭据、剥离与隔离规则、缓解威胁及关键标识符。',
      'topo.panelTitle': 'CAIRN SERVER CORE · 四域数据流',
      'topo.scrollAria': '可滚动的四域安全拓扑图',
      'topo.svgTitle': 'Cairn 四域安全拓扑图',
      'topo.svgDesc': '四域为 loopback、public、visitor 与 clients，均连接到中央 Cairn Server Core，核心连接 PostgreSQL 18。',
      'topo.boundaryLabel': 'DEFAULT-DENY BOUNDARY · 默认拒绝边界',
      'topo.coreSub': '.NET 10 · 单一进程',
      'topo.hint': '点击或聚焦任意节点即可切换检视目标；窄屏下可左右滑动拓扑图，或使用下方区域按钮。',
      'topo.selectorAria': '选择安全区域',
      'zone.loopback.name': '本机直连工作台',
      'zone.loopback.short': '本机直连工作台',
      'zone.public.name': '公网管理面与配对',
      'zone.public.short': '公网管理面与一次性配对',
      'zone.visitor.name': '受限访客域',
      'zone.visitor.short': '受限访客域',
      'zone.clients.name': '离线桌面与 AI Agent',
      'zone.clients.short': '离线桌面与 AI Agent',
      'axis.loopback': '本机直连',
      'axis.public': '一次性配对',
      'axis.visitor': '只读访客',
      'axis.clients': '委托客户端',
      'inspector.kickerPrefix': '信任域',
      'inspector.axisAria': '信任轴',
      'inspector.trustLabel': '信任等级',
      'inspector.authLabel': '认证凭据',
      'inspector.rulesLabel': '剥离 / 隔离规则',
      'inspector.threatsLabel': '缓解威胁',
      'inspector.routesLabel': '关键路由与标识符',
      'inspector.zoneChanged': '已切换检视目标：{zone}',

      'sim.kicker': 'DEPLOYMENT SIMULATOR · 部署形态',
      'sim.title': '同一套边界，三种暴露面',
      'sim.lead': '切换部署形态，实时查看七项安全态势与生效配置如何收紧或放开；复制按钮会带走当前形态的环境变量示例。',
      'sim.modesAria': '选择部署形态',
      'mode.loopback.name': '本机回环',
      'mode.loopback.sub': '127.0.0.1 / ::1 · 单机直连',
      'mode.lan.name': '局域网 / NAS',
      'mode.lan.sub': '显式私网 HTTP · 配对访问',
      'mode.public.name': '公网 HTTPS 反代',
      'mode.public.sub': '独立站点域 · 默认拒绝',
      'sim.matrixTitle': '安全态势矩阵',
      'sim.colDimension': '安全维度',
      'sim.colStatus': '状态',
      'sim.colPolicy': '当前生效策略',
      'sim.tableAria': '安全态势矩阵，可横向滚动',
      'sim.copy': '复制配置',
      'sim.copyAria': '复制当前部署配置',
      'sim.copied': '已复制当前部署配置到剪贴板。',
      'sim.copyFailed': '无法访问剪贴板，已为你选中配置文本，请手动复制。',
      'sim.modeChanged': '已切换到 {mode} 部署形态。',

      'pipe.kicker': 'GATE WALKTHROUGH · 请求安全闸门',
      'pipe.title': '沿着请求，逐闸走完安全路径',
      'pipe.lead': '选择「一次性浏览器配对」或「只读分享与站点隔离」，点击步骤或使用上一步 / 下一步 / 自动播放，查看每一道闸门的动作、关键请求与响应安全头，以及被剥离或阻断的内容。',
      'pipe.flowAria': '选择演练场景',
      'flow.pair.name': '一次性浏览器配对',
      'flow.pair.sub': '/pair-web#k=... → HttpOnly 会话',
      'flow.share.name': '只读分享与站点隔离',
      'flow.share.sub': '凭证剥离 → iframe srcdoc → CSP 沙箱',
      'pipe.stepsTitle': '请求路径 · 5 个闸门',
      'pipe.stepsAria': '请求闸门步骤',
      'pipe.controlsAria': '演练控制',
      'pipe.prev': '上一步',
      'pipe.next': '下一步',
      'pipe.autoPlay': '自动播放',
      'pipe.pause': '暂停播放',
      'pipe.request': '请求',
      'pipe.response': '响应安全头',
      'pipe.stripped': '剥离与阻断',
      'pipe.gatePrefix': '闸门',
      'pipe.stepStatus': '第 {current} / {total} 步：{title}',
      'pipe.autoStopped': '已到达最后一道闸门，自动播放结束。',

      'footer.tagline': '把分散的笔记、站点与待办，叠成只属于你的路标。',
      'footer.langLabel': '语言 / Language'
    },
    en: {
      __title: 'Cairn — Single-Owner Architecture & Security Boundaries',
      __desc: 'Interactive Cairn architecture and security atlas: four-domain security topology, deployment and isolation simulator, and a request gate walkthrough.',
      skip: 'Skip to main content',
      'brand.home': 'Cairn home',
      'nav.label': 'Primary navigation',
      'nav.mobileLabel': 'Mobile navigation',
      'nav.openMenu': 'Open menu',
      'nav.closeMenu': 'Close menu',
      'nav.topology': 'Topology',
      'nav.simulator': 'Simulator',
      'nav.pipeline': 'Gate Walkthrough',
      'nav.home': 'Home',
      'lang.label': 'Language switcher',

      'hero.kicker': 'CAIRN ARCHITECTURE · SINGLE-OWNER SECURITY MODEL',
      'hero.titleA': 'One owner.',
      'hero.titleB': 'Four boundaries.',
      'hero.lead': 'Cairn runs on a passwordless, default-deny boundary. A single LocalOwner, one-time SHA-256 pairing, and response-level isolation share one trust model: four trust domains, each with exactly one legitimate path, and visitors or Agents see only the page explicitly allowed.',
      'hero.ctaTopology': 'Inspect the topology',
      'hero.ctaSimulator': 'Open the simulator',
      'hero.ctaPipeline': 'Walk through the gates',
      'hero.metaLabel': 'Core boundaries',
      'hero.meta1': 'No password login form',
      'hero.meta2': 'One-time SHA-256 pairing',
      'hero.meta3': 'Response-level sandboxing',
      'hero.figureBadge': 'Single owner · Default-deny',
      'hero.svgTitle': 'Cairn single-owner four-domain boundary diagram',
      'hero.svgDesc': 'LocalOwner and the Cairn core sit in the center, surrounded by loopback, public pairing, scoped visitor, and offline client domains.',
      'hero.ownerCaption': 'Single principal · single-owner workspace',
      'hero.pillLoopback': 'Local direct workbench',
      'hero.pillPublic': 'Public pairing gate',
      'hero.pillVisitor': 'Scoped visitors',
      'hero.pillClients': 'Offline & AI Agents',
      'hero.figCaption': 'Four domains around one core; every path crosses a boundary gate first.',
      'pillars.aria': 'Three architecture pillars',
      'pillar.one.title': 'Single owner',
      'pillar.one.desc': 'One LocalOwner and one business principal, designed strictly for single-owner self-hosting. Every data route is default-deny.',
      'pillar.two.title': 'Passwordless pairing',
      'pillar.two.desc': 'No password login form. Desktop uses cairn://pair; browsers redeem /pair-web#k=... through an explicit POST into an HttpOnly session. Keys are stored only as SHA-256 hashes and claimed in one transaction.',
      'pillar.three.title': 'Response isolation',
      'pillar.three.desc': 'Visitor routes strip management cookies and Authorization first. Shared documents render in a scriptless iframe srcdoc; Sites run on dedicated hosts or in a CSP sandbox without allow-same-origin.',

      'topo.kicker': 'BOUNDARY ATLAS · FOUR-DOMAIN TOPOLOGY',
      'topo.title': 'One legitimate path per entry point',
      'topo.lead': 'Click any node in the topology, focus it with the keyboard, or use the zone buttons below to inspect that trust domain\u2019s credentials, strip and isolation rules, mitigated threats, and key identifiers.',
      'topo.panelTitle': 'CAIRN SERVER CORE · FOUR-DOMAIN DATA FLOWS',
      'topo.scrollAria': 'Scrollable four-domain security topology diagram',
      'topo.svgTitle': 'Cairn four-domain security topology diagram',
      'topo.svgDesc': 'The four domains loopback, public, visitor, and clients connect to Cairn Server Core, which connects to PostgreSQL 18.',
      'topo.boundaryLabel': 'DEFAULT-DENY BOUNDARY',
      'topo.coreSub': '.NET 10 · single process',
      'topo.hint': 'Click or focus any node to switch the inspector; on narrow screens swipe the diagram sideways or use the zone buttons below.',
      'topo.selectorAria': 'Select a security zone',
      'zone.loopback.name': 'Local Direct Workbench',
      'zone.loopback.short': 'Local direct workbench',
      'zone.public.name': 'Public Management & Pairing',
      'zone.public.short': 'Public management & one-time pairing',
      'zone.visitor.name': 'Scoped Visitor Surface',
      'zone.visitor.short': 'Scoped visitor surface',
      'zone.clients.name': 'Offline Desktop & AI Agents',
      'zone.clients.short': 'Offline desktop & AI Agents',
      'axis.loopback': 'Direct local',
      'axis.public': 'One-time pairing',
      'axis.visitor': 'Read-only visitor',
      'axis.clients': 'Delegated client',
      'inspector.kickerPrefix': 'TRUST DOMAIN',
      'inspector.axisAria': 'Trust axis',
      'inspector.trustLabel': 'Trust level',
      'inspector.authLabel': 'Authentication credential',
      'inspector.rulesLabel': 'Strip / isolation rules',
      'inspector.threatsLabel': 'Mitigated threats',
      'inspector.routesLabel': 'Key routes & identifiers',
      'inspector.zoneChanged': 'Inspecting: {zone}',

      'sim.kicker': 'DEPLOYMENT SIMULATOR',
      'sim.title': 'One boundary model, three exposures',
      'sim.lead': 'Switch deployment shape to see seven security posture rows and the effective configuration tighten or relax in real time; the copy button takes the env sample for the active mode.',
      'sim.modesAria': 'Select a deployment mode',
      'mode.loopback.name': 'Local loopback',
      'mode.loopback.sub': '127.0.0.1 / ::1 · single machine',
      'mode.lan.name': 'Private LAN / NAS',
      'mode.lan.sub': 'Explicit LAN HTTP · paired access',
      'mode.public.name': 'Public HTTPS proxy',
      'mode.public.sub': 'Dedicated sites host · default-deny',
      'sim.matrixTitle': 'Security posture matrix',
      'sim.colDimension': 'Security dimension',
      'sim.colStatus': 'Status',
      'sim.colPolicy': 'Effective policy',
      'sim.tableAria': 'Security posture matrix, horizontally scrollable',
      'sim.copy': 'Copy config',
      'sim.copyAria': 'Copy current deployment configuration',
      'sim.copied': 'Copied the current deployment config to the clipboard.',
      'sim.copyFailed': 'Clipboard unavailable. The config text is selected so you can copy it manually.',
      'sim.modeChanged': 'Switched to {mode} deployment mode.',

      'pipe.kicker': 'GATE WALKTHROUGH · REQUEST SECURITY GATES',
      'pipe.title': 'Follow a request through every security gate',
      'pipe.lead': 'Choose one-time browser pairing or read-only sharing and Sites isolation. Click a step or use Previous, Next, and Autoplay to inspect each gate\u2019s action, key request and response headers, and everything stripped or blocked.',
      'pipe.flowAria': 'Select a walkthrough scenario',
      'flow.pair.name': 'One-time browser pairing',
      'flow.pair.sub': '/pair-web#k=... → HttpOnly session',
      'flow.share.name': 'Read-only share & Sites isolation',
      'flow.share.sub': 'Credential strip → iframe srcdoc → CSP sandbox',
      'pipe.stepsTitle': 'Request path · 5 gates',
      'pipe.stepsAria': 'Request gate steps',
      'pipe.controlsAria': 'Walkthrough controls',
      'pipe.prev': 'Previous',
      'pipe.next': 'Next',
      'pipe.autoPlay': 'Autoplay',
      'pipe.pause': 'Pause',
      'pipe.request': 'Request',
      'pipe.response': 'Response security headers',
      'pipe.stripped': 'Stripped & blocked',
      'pipe.gatePrefix': 'GATE',
      'pipe.stepStatus': 'Step {current} of {total}: {title}',
      'pipe.autoStopped': 'Reached the final gate; autoplay stopped.',

      'footer.tagline': 'Stack your scattered notes, sites, and tasks into a trail of your own.',
      'footer.langLabel': 'Language / 语言'
    }
  };

  const ZONES = {
    loopback: {
      num: '01',
      zh: {
        name: '本机直连工作台',
        sub: 'Local Direct Workbench',
        trust: '高信任 · 仅限已验证的直连回环',
        auth: 'PersonalLocal 免密引导仅对已验证的直连回环浏览器生效，可用 CAIRN_LOOPBACK_REQUIRE_PAIRING 强制关闭。会话使用 Host-only 的 cairn_session 与 cairn_csrf。',
        rules: [
          'Host 与实际绑定端口双重校验，拒绝非本机 Host 与 DNS Rebinding',
          '在 UseForwardedHeaders 之前捕获原始 socket 地址；Forwarded、X-Forwarded-*、X-Real-IP 或 CAIRN_KNOWN_PROXIES 命中即丧失回环信任',
          '顶层导航（Sec-Fetch-Site: none）只返回无数据 SPA 壳，再引导建立回环会话',
          '全局防伪校验可信 Origin、Sec-Fetch-Site: same-origin（缺失即拒绝）与 X-CSRF-TOKEN'
        ],
        threats: ['DNS Rebinding', '跨站请求伪造 CSRF', '代理头伪造', '本机端口误暴露'],
        routes: [
          ['127.0.0.1:18760 / [::1]:18760', '唯一回环监听面'],
          ['/v1/*', '默认拒绝鉴权的数据路由'],
          ['Sec-Fetch-Site: none → same-origin', '顶层导航到会话引导']
        ],
        ids: ['PersonalLocal', 'LocalOwner', 'cairn_session', 'cairn_csrf']
      },
      en: {
        name: 'Local Direct Workbench',
        sub: 'loopback · 127.0.0.1 / ::1',
        trust: 'High trust · verified direct loopback only',
        auth: 'PersonalLocal passwordless bootstrap applies only to verified direct loopback browsers and can be disabled with CAIRN_LOOPBACK_REQUIRE_PAIRING. Sessions use host-only cairn_session and cairn_csrf cookies.',
        rules: [
          'Validate both Host and the actual bound port; reject non-local Host headers and DNS rebinding',
          'Capture the raw socket peer before UseForwardedHeaders; any Forwarded, X-Forwarded-*, X-Real-IP header or CAIRN_KNOWN_PROXIES hit forfeits loopback trust',
          'Top-level navigations (Sec-Fetch-Site: none) receive only the data-free SPA shell, which then bootstraps a loopback session',
          'Global antiforgery requires a trusted Origin, Sec-Fetch-Site: same-origin (missing header denied), and X-CSRF-TOKEN'
        ],
        threats: ['DNS rebinding', 'Cross-site request forgery (CSRF)', 'Proxy header spoofing', 'Accidental local port exposure'],
        routes: [
          ['127.0.0.1:18760 / [::1]:18760', 'Only loopback listener surface'],
          ['/v1/*', 'Default-deny data routes'],
          ['Sec-Fetch-Site: none → same-origin', 'Top-level navigation to session bootstrap']
        ],
        ids: ['PersonalLocal', 'LocalOwner', 'cairn_session', 'cairn_csrf']
      }
    },
    public: {
      num: '02',
      zh: {
        name: '公网管理面与一次性配对',
        sub: 'Public Management & One-time Pairing',
        trust: '默认拒绝 · 配对后仅单所有者可访问',
        auth: '一次性密钥经 /pair-web#k=... URL Fragment 传递，不在请求行或日志出现；仅在用户显式确认 POST 后换发 HttpOnly 会话。密钥只以 SHA-256 哈希存于 device_pairing_codes，默认 TTL 10 分钟。',
        rules: [
          '公网域名强制 HTTPS 并发送 HSTS；CAIRN_PUBLIC_BASE_URL 或 CAIRN_SITES_BASE_URL 为公网 http:// 时启动即 Fail-fast',
          '单事务原子认领 code_hash、target_kind、client_id 与 LocalOwner.AuthVersion；令牌失败时回滚或撤销孤立授权',
          'CanonicalOriginResolver 只使用已验证的 CAIRN_PUBLIC_BASE_URL 或可信本机/局域网绑定源，从不回显未校验 Host',
          '配对与解锁端点纳入 auth 速率限制；请求体与查询日志脱敏 k / pairing_code；未配对访客只见零数据引导页'
        ],
        threats: ['配对码重放与爆破', '协议降级与明文窃听', 'Host 头注入 / 开放重定向', '孤立授权残留'],
        routes: [
          ['/pair-web#k=...', 'URL Fragment 一次性认领，显式 POST 消费'],
          ['/connect/* · /v1/* · /mcp', '配对后才可访问的管理面'],
          ['Set-Cookie · Strict-Transport-Security', '公网强制 Secure 与 HSTS']
        ],
        ids: ['device_pairing_codes', 'LocalOwner.AuthVersion', 'CanonicalOriginResolver', 'PersonalOidc']
      },
      en: {
        name: 'Public Management & One-time Pairing',
        sub: 'public · HTTPS · /pair-web#k=...',
        trust: 'Default-deny · single owner only after pairing',
        auth: 'One-time keys travel in the /pair-web#k=... URL fragment and never reach request lines or logs; an explicit confirm POST exchanges them for an HttpOnly session. Only a SHA-256 hash is stored in device_pairing_codes with a default 10-minute TTL.',
        rules: [
          'Public origins enforce HTTPS and emit HSTS; plain http:// CAIRN_PUBLIC_BASE_URL or CAIRN_SITES_BASE_URL fails fast at startup',
          'One transaction atomically claims code_hash, target_kind, client_id, and LocalOwner.AuthVersion; token failures roll back or revoke orphaned authorizations',
          'CanonicalOriginResolver uses only a validated CAIRN_PUBLIC_BASE_URL or trusted local/LAN bound origin and never reflects an unvalidated Host header',
          'Pairing and unlock endpoints use auth rate limiting; body and query logs are suppressed or redacted for k / pairing_code; unpaired visitors see only a zero-data guide'
        ],
        threats: ['Pairing code replay and brute force', 'Protocol downgrade and cleartext interception', 'Host header injection / open redirect', 'Orphaned authorization residue'],
        routes: [
          ['/pair-web#k=...', 'One-time claim via URL fragment and explicit POST'],
          ['/connect/* · /v1/* · /mcp', 'Management plane available only after pairing'],
          ['Set-Cookie · Strict-Transport-Security', 'Secure cookies and HSTS enforced in public mode']
        ],
        ids: ['device_pairing_codes', 'LocalOwner.AuthVersion', 'CanonicalOriginResolver', 'PersonalOidc']
      }
    },
    visitor: {
      num: '03',
      zh: {
        name: '受限访客域',
        sub: 'Scoped Visitor Surface',
        trust: '只读隔离 · 零管理凭据',
        auth: '仅 owner 主动启用的只读分享 /share/{slug}（可选 PBKDF2-SHA256 访问码、TTL、暂停与永久禁用）与已发布 Sites。访客只持有限定路径的 cairn_share、cairn_site_<siteId> 或 cairn_public_<siteId>。',
        rules: [
          '进入 /share/*、/s/*、/p/* 或站点主机处理前，剥离 cairn_session、cairn_refresh、cairn_csrf 与 Authorization 头',
          '净化后的文档 HTML 进入无脚本 iframe srcdoc（不含 allow-scripts）；图片与媒体绑定版本化限时令牌',
          '配置 CAIRN_SITES_BASE_URL 时使用与主站不同的主机名，并在站点域屏蔽 /v1/*、/mcp、/pair-web、/connect/*（404）',
          '未配置站点域时 /s/{siteId}/ 与 /p/{slug} 下发省略 allow-same-origin 的 CSP 沙箱；PDF 与附件强制 attachment + CSP: sandbox; default-src \'none\''
        ],
        threats: ['存储型 XSS', 'Cookie 跨面泄露', '站点脚本越权读取管理会话', '同源 CSRF / 开放重定向'],
        routes: [
          ['/share/{slug}', '无脚本 iframe srcdoc 只读分享'],
          ['/s/{siteId}/ · /p/{slug}', 'CSP 沙箱（省略 allow-same-origin）'],
          ['*.sites.*', '独立站点源，管理路由一律 404'],
          ['/_viewer/pdf/', '一次性 MessageChannel 传递 PDF 字节']
        ],
        ids: ['cairn_share', 'cairn_site_<siteId>', 'cairn_public_<siteId>', 'SiteCspPolicy']
      },
      en: {
        name: 'Scoped Visitor Surface',
        sub: 'visitor · /share/{slug} · *.sites.*',
        trust: 'Read-only isolation · zero management credentials',
        auth: 'Only owner-enabled read-only /share/{slug} links (optional PBKDF2-SHA256 passcode, TTL, pause, and permanent disable) and published Sites. Visitors hold only path-scoped cairn_share, cairn_site_<siteId>, or cairn_public_<siteId> cookies.',
        rules: [
          'Strip cairn_session, cairn_refresh, cairn_csrf, and Authorization before handling /share/*, /s/*, /p/*, or site-host requests',
          'Sanitized document HTML renders in a scriptless iframe srcdoc (no allow-scripts); images and media bind to versioned, time-limited tokens',
          'When CAIRN_SITES_BASE_URL is set, sites use a distinct hostname and /v1/*, /mcp, /pair-web, /connect/* return 404 on site hosts',
          'With no sites base URL, /s/{siteId}/ and /p/{slug} use a CSP sandbox omitting allow-same-origin; PDFs and attachments force attachment + CSP: sandbox; default-src \'none\''
        ],
        threats: ['Stored XSS', 'Cookie leakage across surfaces', 'Site scripts reading owner sessions', 'Same-origin CSRF / open redirect'],
        routes: [
          ['/share/{slug}', 'Read-only share in a scriptless iframe srcdoc'],
          ['/s/{siteId}/ · /p/{slug}', 'CSP sandbox omitting allow-same-origin'],
          ['*.sites.*', 'Dedicated site origin; management routes return 404'],
          ['/_viewer/pdf/', 'PDF bytes passed over one-time MessageChannel']
        ],
        ids: ['cairn_share', 'cairn_site_<siteId>', 'cairn_public_<siteId>', 'SiteCspPolicy']
      }
    },
    clients: {
      num: '04',
      zh: {
        name: '离线桌面与 AI Agent',
        sub: 'Offline Desktop & AI Agents',
        trust: '受委托客户端 · 最小权限令牌',
        auth: '已配对 OpenIddict device 令牌（桌面 / CLI）或具名个人 MCP 令牌（/mcp 受众 + cairn.read / cairn.write）。device 与 mcp Bearer 令牌均不得签发配对码、新令牌或管理设备。',
        rules: [
          'Tauri 2 使用 SQLCipher 加密本地库、加密 Blob 缓存与 Outbox 离线队列；断网修改即时落盘，重连后安全合并',
          '系统钥匙串 cairn-desktop / cairn-cli 分开保存凭据，各自拥有隔离的跨进程刷新锁',
          '公网非私网地址强制 HTTPS；明文 HTTP 仅限回环或明确同意的私网主机（RFC 1918、CGNAT/Tailscale、已解析 .local），拒绝跨源降级重定向',
          '配对密钥优先经 --code-stdin 或环境变量传递，不进入命令行参数、聊天记录或明文日志'
        ],
        threats: ['设备丢失与本地缓存泄露', 'Bearer 令牌权限蔓延', '中间人降级与重定向', '配对密钥进入命令行历史'],
        routes: [
          ['cairn://pair', '桌面一次性配对深链'],
          ['/mcp', '个人具名 Bearer 令牌与作用域限制'],
          ['/v1/*', 'device 令牌或浏览器会话访问'],
          ['cairn auth pair --code-stdin', '密钥经标准输入传递']
        ],
        ids: ['io.cairn.desktop', 'cairn-desktop', 'cairn-cli', 'cairn-mcp', 'cairn.read / cairn.write']
      },
      en: {
        name: 'Offline Desktop & AI Agents',
        sub: 'clients · SQLCipher · /mcp',
        trust: 'Delegated clients · least-privilege tokens',
        auth: 'Paired OpenIddict device tokens for desktop and CLI, or named personal MCP tokens (/mcp audience plus cairn.read / cairn.write). Neither device nor mcp Bearer tokens may issue pairing codes, mint new tokens, or manage devices.',
        rules: [
          'Tauri 2 uses SQLCipher encrypted storage, encrypted Blob cache, and an Outbox offline queue; offline edits persist immediately and reconcile safely on reconnect',
          'OS keyrings cairn-desktop and cairn-cli store credentials separately with isolated cross-process refresh locks',
          'Non-private public origins require HTTPS; plain HTTP is limited to loopback or explicitly consented private hosts (RFC 1918, CGNAT/Tailscale, resolved .local) with cross-origin downgrade redirects rejected',
          'Pairing keys travel via --code-stdin or environment variables, never argv, chat transcripts, or plaintext logs'
        ],
        threats: ['Lost devices and local cache exposure', 'Bearer token privilege creep', 'Man-in-the-middle downgrade and redirects', 'Pairing secrets leaking into shell history'],
        routes: [
          ['cairn://pair', 'One-time desktop pairing deep link'],
          ['/mcp', 'Named personal Bearer tokens with scoped access'],
          ['/v1/*', 'Accessed with device tokens or browser sessions'],
          ['cairn auth pair --code-stdin', 'Pairing key passed over stdin']
        ],
        ids: ['io.cairn.desktop', 'cairn-desktop', 'cairn-cli', 'cairn-mcp', 'cairn.read / cairn.write']
      }
    }
  };

  const MODE_ORDER = ['loopback', 'lan', 'public'];

  const MODES = {
    loopback: {
      zh: {
        name: '本机回环',
        summary: '暴露面：仅本机回环 · 无公网入口',
        note: '单机桌面或同机服务端：回环直连可享 PersonalLocal 免密引导，也可随时开启强制配对。',
        code: [
          '# 本机回环 · 单机直连',
          'CAIRN_AUTH_MODE=PersonalLocal',
          'CAIRN_BIND_HOST=127.0.0.1',
          'CAIRN_PORT=18760',
          'CAIRN_PUBLIC_BASE_URL=',
          'CAIRN_SITES_BASE_URL=',
          'CAIRN_KNOWN_PROXIES=',
          'CAIRN_LOOPBACK_REQUIRE_PAIRING=false'
        ].join('\n'),
        rows: [
          { dim: '监听与暴露面', badge: '仅回环', type: 'ok', detail: '仅绑定 127.0.0.1 / ::1 与固定端口 18760，不对局域网或公网网卡开放。' },
          { dim: '传输与 Host 校验', badge: 'HTTP 回环', type: 'info', detail: '明文 HTTP 仅限回环；Host 与实际绑定端口双重校验，拒绝非本机 Host 与 DNS Rebinding。' },
          { dim: '回环免密 PersonalLocal', badge: '受控启用', type: 'gate', detail: '仅对已验证的直连回环浏览器生效，可用 CAIRN_LOOPBACK_REQUIRE_PAIRING 强制改为配对。' },
          { dim: '认证与配对', badge: '一次性配对', type: 'ok', detail: '无账密表单；cairn://pair 与 /pair-web#k=... 的一次性密钥仅存 SHA-256 哈希并单事务认领。' },
          { dim: 'Cookie 与 CSRF', badge: 'Host-only + CSRF', type: 'ok', detail: 'cairn_session / cairn_refresh / cairn_csrf 不设 Domain；全局校验 Origin、Sec-Fetch-Site 与 X-CSRF-TOKEN。' },
          { dim: '访客与 Sites 隔离', badge: '响应级沙箱', type: 'ok', detail: '/share/{slug} 使用无脚本 iframe srcdoc；Sites 走不含 allow-same-origin 的 CSP 沙箱，并剥离管理 Cookie 与 Authorization。' },
          { dim: '代理与转发头', badge: '直连才可信', type: 'ok', detail: '在 UseForwardedHeaders 前捕获原始 socket；任何 Forwarded、X-Forwarded-*、X-Real-IP 头或已知代理命中即取消回环信任。' }
        ]
      },
      en: {
        name: 'Local loopback',
        summary: 'Exposure: local loopback only · no public entry',
        note: 'Single desktop or same-machine server: direct loopback gets PersonalLocal passwordless bootstrap and can still require pairing.',
        code: [
          '# Local loopback · single machine',
          'CAIRN_AUTH_MODE=PersonalLocal',
          'CAIRN_BIND_HOST=127.0.0.1',
          'CAIRN_PORT=18760',
          'CAIRN_PUBLIC_BASE_URL=',
          'CAIRN_SITES_BASE_URL=',
          'CAIRN_KNOWN_PROXIES=',
          'CAIRN_LOOPBACK_REQUIRE_PAIRING=false'
        ].join('\n'),
        rows: [
          { dim: 'Listener & exposure', badge: 'Loopback only', type: 'ok', detail: 'Binds only 127.0.0.1 / ::1 on port 18760; no LAN or public network interface is opened.' },
          { dim: 'Transport & Host checks', badge: 'Loopback HTTP', type: 'info', detail: 'Cleartext HTTP stays on loopback. Host and the actual bound port are both validated against non-local Host headers and DNS rebinding.' },
          { dim: 'PersonalLocal loopback trust', badge: 'Scoped on', type: 'gate', detail: 'Applies only to verified direct loopback browsers and can be replaced with mandatory pairing via CAIRN_LOOPBACK_REQUIRE_PAIRING.' },
          { dim: 'Auth & pairing', badge: 'One-time pairing', type: 'ok', detail: 'No password form. cairn://pair and /pair-web#k=... keys are stored only as SHA-256 hashes and claimed in a single transaction.' },
          { dim: 'Cookies & CSRF', badge: 'Host-only + CSRF', type: 'ok', detail: 'cairn_session, cairn_refresh, and cairn_csrf omit Domain; global checks cover Origin, Sec-Fetch-Site, and X-CSRF-TOKEN.' },
          { dim: 'Visitor & Sites isolation', badge: 'Response sandbox', type: 'ok', detail: '/share/{slug} renders inside a scriptless iframe srcdoc; Sites use a CSP sandbox without allow-same-origin and strip management cookies and Authorization.' },
          { dim: 'Proxy & forwarding headers', badge: 'Direct only', type: 'ok', detail: 'The raw socket is captured before UseForwardedHeaders; any Forwarded, X-Forwarded-*, X-Real-IP header, or known proxy hit forfeits loopback trust.' }
        ]
      }
    },
    lan: {
      zh: {
        name: '局域网 / NAS',
        summary: '暴露面：私网局域网 · 需显式同意 HTTP',
        note: '家庭局域网与 NAS：仅在显式同意私网 HTTP 时开放浏览器明文访问，其他来源仍须完成一次性配对。',
        code: [
          '# 局域网 / NAS · 显式私网主机',
          'CAIRN_AUTH_MODE=PersonalLocal',
          'CAIRN_BIND_HOST=0.0.0.0',
          'CAIRN_PORT=18760',
          'CAIRN_PUBLIC_BASE_URL=http://192.168.1.20:18760',
          'CAIRN_ALLOW_LAN_HTTP=true',
          'CAIRN_SITES_BASE_URL=',
          'CAIRN_KNOWN_PROXIES='
        ].join('\n'),
        rows: [
          { dim: '监听与暴露面', badge: '私网监听', type: 'info', detail: '监听局域网网卡，仅建议 RFC 1918、CGNAT/Tailscale 或已解析 .local 的私网主机访问。' },
          { dim: '传输与 Host 校验', badge: '显式私网 HTTP', type: 'gate', detail: '需显式开启 CAIRN_ALLOW_LAN_HTTP=true 才允许浏览器明文 HTTP；拒绝跨源降级重定向，公网地址仍强制 https://。' },
          { dim: '回环免密 PersonalLocal', badge: '不适用', type: 'off', detail: '非直连回环请求一律鉴权；经代理、带转发头或来自私网其他设备的流量不享免密引导。' },
          { dim: '认证与配对', badge: '配对后访问', type: 'gate', detail: '桌面与 CLI 使用已配对 OpenIddict device 令牌；浏览器通过一次性配对换取 HttpOnly 会话，私网 HTTP 下按配置放宽 Secure 并保持有限寿命。' },
          { dim: 'Cookie 与 CSRF', badge: 'Host-only + CSRF', type: 'ok', detail: 'Cookie 不设 Domain 并支持独立撤销；写操作仍强制可信 Origin、Sec-Fetch-Site: same-origin 与 X-CSRF-TOKEN。' },
          { dim: '访客与 Sites 隔离', badge: '沙箱剥离', type: 'ok', detail: '访客入口剥离 cairn_session / cairn_refresh / cairn_csrf 与 Authorization；分享使用无脚本 iframe srcdoc，站点默认无源 CSP 沙箱。' },
          { dim: '代理与转发头', badge: '按边界降权', type: 'gate', detail: '来自反代的流量须配置 CAIRN_KNOWN_PROXIES；命中代理、独立代理端口或任何转发头即禁止回环免登。' }
        ]
      },
      en: {
        name: 'Private LAN / NAS',
        summary: 'Exposure: private LAN · explicit HTTP consent required',
        note: 'Home LAN and NAS: cleartext browser access requires explicit private-LAN HTTP consent, while all other traffic must still pair.',
        code: [
          '# Private LAN / NAS · explicit private host',
          'CAIRN_AUTH_MODE=PersonalLocal',
          'CAIRN_BIND_HOST=0.0.0.0',
          'CAIRN_PORT=18760',
          'CAIRN_PUBLIC_BASE_URL=http://192.168.1.20:18760',
          'CAIRN_ALLOW_LAN_HTTP=true',
          'CAIRN_SITES_BASE_URL=',
          'CAIRN_KNOWN_PROXIES='
        ].join('\n'),
        rows: [
          { dim: 'Listener & exposure', badge: 'Private LAN bind', type: 'info', detail: 'Listens on the LAN interface for RFC 1918, CGNAT/Tailscale, or resolved .local private hosts only.' },
          { dim: 'Transport & Host checks', badge: 'Explicit LAN HTTP', type: 'gate', detail: 'Browser HTTP requires CAIRN_ALLOW_LAN_HTTP=true; cross-origin downgrade redirects are rejected and public origins still require https://.' },
          { dim: 'PersonalLocal loopback trust', badge: 'Not applicable', type: 'off', detail: 'Non-loopback requests always authenticate; proxies, forwarding headers, and other LAN devices never receive loopback trust.' },
          { dim: 'Auth & pairing', badge: 'Paired access', type: 'gate', detail: 'Desktop and CLI use paired OpenIddict device tokens; browsers exchange one-time pairing for an HttpOnly session, relaxing Secure only for consented LAN HTTP with shorter lifetimes and revocation.' },
          { dim: 'Cookies & CSRF', badge: 'Host-only + CSRF', type: 'ok', detail: 'Cookies omit Domain and support independent revocation; mutations still require trusted Origin, Sec-Fetch-Site: same-origin, and X-CSRF-TOKEN.' },
          { dim: 'Visitor & Sites isolation', badge: 'Sandbox strip', type: 'ok', detail: 'Visitor routes strip cairn_session, cairn_refresh, cairn_csrf, and Authorization; shares use scriptless iframe srcdoc and Sites default to an opaque CSP sandbox.' },
          { dim: 'Proxy & forwarding headers', badge: 'Boundary downgrade', type: 'gate', detail: 'Proxy traffic must be declared in CAIRN_KNOWN_PROXIES; a known proxy, dedicated proxy port, or any forwarding header denies loopback trust.' }
        ]
      }
    },
    public: {
      zh: {
        name: '公网 HTTPS 反代',
        summary: '暴露面：公网 HTTPS · 反代后默认拒绝',
        note: '公网云主机：HTTPS 反代前置并强制 HSTS，独立站点域隔离管理面；未配对访客只能看到零数据引导页。',
        code: [
          '# 公网 HTTPS 反代 + 独立站点域',
          'CAIRN_AUTH_MODE=PersonalLocal',
          'CAIRN_BIND_HOST=0.0.0.0',
          'CAIRN_PORT=18760',
          'CAIRN_PUBLIC_BASE_URL=https://cairn.example.com',
          'CAIRN_SITES_BASE_URL=https://sites.example.com',
          'CAIRN_SITES_WILDCARD_ENABLED=true',
          'CAIRN_KNOWN_PROXIES=127.0.0.1',
          'CAIRN_LOOPBACK_REQUIRE_PAIRING=true'
        ].join('\n'),
        rows: [
          { dim: '监听与暴露面', badge: '公网 HTTPS 反代', type: 'ok', detail: '仅由 Caddy / Nginx 终止 TLS 后转发至本机；按 CAIRN_PUBLIC_BASE_URL 暴露管理域，并可为站点配置独立域名。' },
          { dim: '传输与 Host 校验', badge: '强制 HTTPS + HSTS', type: 'ok', detail: '公网基址非 https:// 时启动即 Fail-fast；CanonicalOriginResolver 只使用已验证来源，从不回显未校验 Host。' },
          { dim: '回环免密 PersonalLocal', badge: '完全禁用', type: 'off', detail: '反代流量一律禁止回环免登；未配对访客只看到零数据引导页与 /pair-web#k=... 一次性配对入口。' },
          { dim: '认证与配对', badge: '一次性 + 限流', type: 'gate', detail: '/pair-web#k=... 经显式 POST 确认并受 auth 速率限制；SHA-256 哈希在单事务中原子抢占，失败即回滚或撤销孤立授权。' },
          { dim: 'Cookie 与 CSRF', badge: 'Secure + HSTS', type: 'ok', detail: '管理 Cookie 强制 Secure、HttpOnly、SameSite 且无 Domain；写操作继续经过全局防伪中间件校验。' },
          { dim: '访客与 Sites 隔离', badge: '独立域 / 无源沙箱', type: 'ok', detail: '配置 CAIRN_SITES_BASE_URL 时使用不同主机名并屏蔽 /v1/*、/mcp、/pair-web、/connect/*（404）；未配置时站点运行于不含 allow-same-origin 的 CSP 沙箱。' },
          { dim: '代理与转发头', badge: '反代识别 + 降权', type: 'gate', detail: '捕获原始 socket 并核对 CAIRN_KNOWN_PROXIES；即使上游代理省略转发头，代理流量也不得获得回环信任。' }
        ]
      },
      en: {
        name: 'Public HTTPS proxy',
        summary: 'Exposure: public HTTPS · default-deny behind proxy',
        note: 'Public VPS: TLS terminates at the reverse proxy with mandatory HSTS and a dedicated sites host; unpaired visitors see only the zero-data guide.',
        code: [
          '# Public HTTPS reverse proxy + dedicated sites host',
          'CAIRN_AUTH_MODE=PersonalLocal',
          'CAIRN_BIND_HOST=0.0.0.0',
          'CAIRN_PORT=18760',
          'CAIRN_PUBLIC_BASE_URL=https://cairn.example.com',
          'CAIRN_SITES_BASE_URL=https://sites.example.com',
          'CAIRN_SITES_WILDCARD_ENABLED=true',
          'CAIRN_KNOWN_PROXIES=127.0.0.1',
          'CAIRN_LOOPBACK_REQUIRE_PAIRING=true'
        ].join('\n'),
        rows: [
          { dim: 'Listener & exposure', badge: 'Public HTTPS proxy', type: 'ok', detail: 'Only a Caddy / Nginx TLS proxy reaches the local listener; the management origin is CAIRN_PUBLIC_BASE_URL and sites can use a separate hostname.' },
          { dim: 'Transport & Host checks', badge: 'HTTPS + HSTS forced', type: 'ok', detail: 'A public non-https:// base URL fails fast at startup; CanonicalOriginResolver uses validated origins only and never reflects an unvalidated Host header.' },
          { dim: 'PersonalLocal loopback trust', badge: 'Disabled', type: 'off', detail: 'Proxied traffic never gets loopback trust; unpaired visitors see only the zero-data guide and the one-time /pair-web#k=... pairing entry.' },
          { dim: 'Auth & pairing', badge: 'One-time + rate limit', type: 'gate', detail: '/pair-web#k=... requires explicit POST confirmation under auth rate limiting; a SHA-256 hash is claimed atomically in one transaction, rolling back or revoking orphaned authorizations on failure.' },
          { dim: 'Cookies & CSRF', badge: 'Secure + HSTS', type: 'ok', detail: 'Management cookies are Secure, HttpOnly, SameSite, and host-only; mutations continue through the global antiforgery middleware.' },
          { dim: 'Visitor & Sites isolation', badge: 'Dedicated host / opaque sandbox', type: 'ok', detail: 'With CAIRN_SITES_BASE_URL set, a distinct hostname blocks /v1/*, /mcp, /pair-web, /connect/* (404); otherwise Sites run in a CSP sandbox without allow-same-origin.' },
          { dim: 'Proxy & forwarding headers', badge: 'Proxy aware + downgrade', type: 'gate', detail: 'The raw socket is inspected against CAIRN_KNOWN_PROXIES; even when the proxy omits forwarding headers, proxied traffic forfeits loopback trust.' }
        ]
      }
    }
  };

  function pairStepZh(title, summary, gate, action, method, path, reqHeaders, respHeaders, stripped, note) {
    return { title, summary, gate, action, method, path, reqHeaders, respHeaders, stripped, note };
  }

  const FLOWS = {
    'pair-web': {
      code: 'PAIR-WEB',
      zh: [
        pairStepZh(
          '打开配对链接',
          'GET /pair-web#k=...',
          '链接与 Fragment 边界',
          '浏览器打开 /pair-web#k=...，一次性密钥仅停留在 URL Fragment，不会随请求发送到服务端，也不会进入访问日志或 Referer。',
          'GET',
          '/pair-web#k=<one-time-key>',
          [['Sec-Fetch-Mode', 'navigate'], ['Referer', '(none)']],
          [
            ['Content-Security-Policy', "default-src 'self'; base-uri 'none'; frame-ancestors 'none'"],
            ['Cache-Control', 'no-store'],
            ['Referrer-Policy', 'no-referrer']
          ],
          ['URL Fragment #k 不进入 HTTP 请求行', '未签发任何会话 Cookie'],
          '未配对访问管理面只会拿到零数据引导壳页，不返回工作区名称、最近文档或凭据。'
        ),
        pairStepZh(
          '校验来源与限流',
          'POST 显式确认',
          '来源校验与速率限制',
          '用户显式确认后提交 POST；服务端校验可信 Origin 与 Sec-Fetch-Site，配对端点纳入 auth 速率限制并关闭请求体与查询日志。',
          'POST',
          '/v1/auth/pair-web/redeem',
          [['Origin', 'https://cairn.example.com'], ['Sec-Fetch-Site', 'same-origin'], ['Content-Type', 'application/json']],
          [
            ['Strict-Transport-Security', 'max-age=31536000; includeSubDomains'],
            ['Cache-Control', 'no-store']
          ],
          ['日志中脱敏 k / pairing_code', '中间件抑制配对端点 body / query 日志'],
          '公网 http:// 基址会在启动期 Fail-fast；非可信 Origin 或缺失 Sec-Fetch-Site 的请求直接拒绝。'
        ),
        pairStepZh(
          '原子认领一次性密钥',
          'SHA-256 哈希单事务抢占',
          '一次性密钥认领',
          '服务端对提交密钥计算 SHA-256，与 device_pairing_codes.code_hash 匹配；在单个数据库事务中原子抢占 code_hash、target_kind、client_id 与 LocalOwner.AuthVersion，过期或重放立即失效。',
          'SQL',
          'BEGIN → claim code_hash & AuthVersion → COMMIT',
          [['code_hash', 'SHA-256(key)'], ['target_kind', 'web / desktop / cli'], ['TTL', '默认 10 分钟']],
          [['X-Content-Type-Options', 'nosniff']],
          ['不落库明文密钥', '失败时回滚事务并撤销孤立授权'],
          '授权或会话创建失败时回滚或撤销孤立授权；device 与 mcp 令牌永远不能签发配对码或新令牌。'
        ),
        pairStepZh(
          '签发会话与 Cookie',
          'Host-only HttpOnly Cookie',
          '会话签发',
          '认领成功后建立浏览器会话并返回 Host-only HttpOnly Cookie；公网 HTTPS 强制 Secure，Cookie 不设置 Domain 属性。',
          '200',
          'Set-Cookie × 3',
          [['Origin', 'https://cairn.example.com'], ['Sec-Fetch-Site', 'same-origin'], ['X-CSRF-TOKEN', '<bootstrap token>']],
          [
            ['Set-Cookie', 'cairn_session=…; Path=/; HttpOnly; Secure; SameSite=Lax'],
            ['Set-Cookie', 'cairn_refresh=…; Path=/; HttpOnly; Secure; SameSite=Strict'],
            ['Set-Cookie', 'cairn_csrf=…; Path=/; Secure; SameSite=Lax'],
            ['Strict-Transport-Security', 'max-age=31536000; includeSubDomains']
          ],
          ['不打印、不记录 access / refresh token', 'Fragment 中的一次性密钥已失效'],
          '桌面端可使用 cairn://pair 深链；浏览器会话由 CanonicalOriginResolver 校验后的来源签发。'
        ),
        pairStepZh(
          '进入默认拒绝数据面',
          'GET /v1/workspaces',
          '默认拒绝鉴权',
          '后续 /v1/* 请求携带会话与 CSRF 令牌；所有数据路由默认拒绝鉴权，公网请求不享回环免密，设备令牌与 MCP 令牌被限制在各自作用域内。',
          'GET',
          '/v1/workspaces',
          [['Cookie', 'cairn_session=… (host-only)'], ['X-CSRF-TOKEN', '<required on mutations>'], ['Sec-Fetch-Site', 'same-origin']],
          [
            ['Content-Security-Policy', "default-src 'self'; frame-ancestors 'none'"],
            ['Cache-Control', 'no-store'],
            ['X-Content-Type-Options', 'nosniff']
          ],
          ['无 AllowAnonymous 数据读取端点', 'device / mcp 令牌不可管理设备或签发配对码'],
          '默认拒绝覆盖 /v1/*、/mcp、/pair-web 与 /connect/*；只有 owner 主动开启的分享与 Sites 允许受控访客访问。'
        )
      ],
      en: [
        pairStepZh(
          'Open pairing link',
          'GET /pair-web#k=...',
          'Link & fragment boundary',
          'The browser opens /pair-web#k=.... The one-time key stays in the URL fragment and is never sent to the server, written to access logs, or leaked through Referer.',
          'GET',
          '/pair-web#k=<one-time-key>',
          [['Sec-Fetch-Mode', 'navigate'], ['Referer', '(none)']],
          [
            ['Content-Security-Policy', "default-src 'self'; base-uri 'none'; frame-ancestors 'none'"],
            ['Cache-Control', 'no-store'],
            ['Referrer-Policy', 'no-referrer']
          ],
          ['URL fragment #k never enters the HTTP request line', 'No session cookie is issued yet'],
          'Unpaired management-host visitors receive only a zero-data guide shell with no workspace names, recent documents, or credentials.'
        ),
        pairStepZh(
          'Validate origin & rate limit',
          'Explicit confirm POST',
          'Origin validation & rate limiting',
          'After explicit user confirmation the page submits a POST. The server checks a trusted Origin and Sec-Fetch-Site, applies auth rate limiting to pairing, and suppresses body and query logging.',
          'POST',
          '/v1/auth/pair-web/redeem',
          [['Origin', 'https://cairn.example.com'], ['Sec-Fetch-Site', 'same-origin'], ['Content-Type', 'application/json']],
          [
            ['Strict-Transport-Security', 'max-age=31536000; includeSubDomains'],
            ['Cache-Control', 'no-store']
          ],
          ['Redact k / pairing_code in logs', 'Suppress body and query logs on pairing endpoints'],
          'A public plain http:// base URL fails fast at startup; untrusted Origin or missing Sec-Fetch-Site is rejected outright.'
        ),
        pairStepZh(
          'Atomically claim one-time key',
          'SHA-256 hash in one transaction',
          'One-time key claim',
          'The server hashes the submitted key with SHA-256 and matches device_pairing_codes.code_hash. A single database transaction atomically claims code_hash, target_kind, client_id, and LocalOwner.AuthVersion; expired or replayed keys fail immediately.',
          'SQL',
          'BEGIN → claim code_hash & AuthVersion → COMMIT',
          [['code_hash', 'SHA-256(key)'], ['target_kind', 'web / desktop / cli'], ['TTL', '10 minutes by default']],
          [['X-Content-Type-Options', 'nosniff']],
          ['Never persist the plaintext key', 'Roll back and revoke orphaned authorizations on failure'],
          'If authorization or session creation fails, roll back or revoke orphaned grants. Device and MCP tokens can never issue pairing codes or new tokens.'
        ),
        pairStepZh(
          'Issue session & cookies',
          'Host-only HttpOnly cookies',
          'Session issuance',
          'Once claimed, a browser session is created with host-only HttpOnly cookies. Public HTTPS forces Secure, and cookies never set a Domain attribute.',
          '200',
          'Set-Cookie × 3',
          [['Origin', 'https://cairn.example.com'], ['Sec-Fetch-Site', 'same-origin'], ['X-CSRF-TOKEN', '<bootstrap token>']],
          [
            ['Set-Cookie', 'cairn_session=…; Path=/; HttpOnly; Secure; SameSite=Lax'],
            ['Set-Cookie', 'cairn_refresh=…; Path=/; HttpOnly; Secure; SameSite=Strict'],
            ['Set-Cookie', 'cairn_csrf=…; Path=/; Secure; SameSite=Lax'],
            ['Strict-Transport-Security', 'max-age=31536000; includeSubDomains']
          ],
          ['Never print or log access / refresh tokens', 'The one-time fragment key is now spent'],
          'Desktop clients may use the cairn://pair deep link; browser sessions bind to origins verified by CanonicalOriginResolver.'
        ),
        pairStepZh(
          'Enter the default-deny data plane',
          'GET /v1/workspaces',
          'Default-deny authentication',
          'Subsequent /v1/* calls carry the session and CSRF token. Every data route is default-deny, public traffic never gets loopback trust, and device or MCP tokens stay inside their scopes.',
          'GET',
          '/v1/workspaces',
          [['Cookie', 'cairn_session=… (host-only)'], ['X-CSRF-TOKEN', '<required on mutations>'], ['Sec-Fetch-Site', 'same-origin']],
          [
            ['Content-Security-Policy', "default-src 'self'; frame-ancestors 'none'"],
            ['Cache-Control', 'no-store'],
            ['X-Content-Type-Options', 'nosniff']
          ],
          ['No AllowAnonymous data read endpoints', 'Device / MCP tokens cannot manage devices or mint pairing codes'],
          'Default-deny covers /v1/*, /mcp, /pair-web, and /connect/*; only owner-enabled shares and Sites grant scoped visitor access.'
        )
      ]
    },
    'share-site': {
      code: 'SHARE-SITE',
      zh: [
        pairStepZh(
          '剥离管理凭据',
          '访客路由前置清洗',
          '管理 Cookie / Authorization 剥离',
          '访客访问 /share/{slug}、/s/{siteId}/、/p/{slug} 或站点主机时，服务端在进入处理前剥离管理 Cookie 与 Authorization，只识别限定路径的访客 Cookie。',
          'GET',
          '/share/valley-loop',
          [['Cookie', 'cairn_session=…; cairn_refresh=…; cairn_csrf=…; cairn_share=…'], ['Authorization', 'Bearer <owner device token>'], ['Sec-Fetch-Site', 'none']],
          [
            ['Cache-Control', 'no-store'],
            ['Referrer-Policy', 'no-referrer'],
            ['X-Content-Type-Options', 'nosniff']
          ],
          ['Cookie: cairn_session / cairn_refresh / cairn_csrf', 'Authorization: Bearer …', '管理端导航与工作区元数据'],
          '剥离发生在路由分发之前：任何分享与站点请求都无法接触所有者管理会话。'
        ),
        pairStepZh(
          '可选访问码与状态检查',
          '共享生命周期校验',
          '访问码 · TTL · 生命周期',
          '若分享设置了访问码、有效期或暂停/禁用状态，先校验 PBKDF2-SHA256 访问码与生命周期，并对解锁 POST 施加 auth 速率限制；通过后仅签发 Path=/share/<slug> 的限定 Cookie。',
          'POST',
          '/share/valley-loop/unlock',
          [['Origin', 'https://cairn.example.com'], ['Content-Type', 'application/x-www-form-urlencoded']],
          [
            ['Set-Cookie', 'cairn_share=…; Path=/share/valley-loop; HttpOnly; Secure; SameSite=Lax'],
            ['Strict-Transport-Security', 'max-age=31536000; includeSubDomains'],
            ['Cache-Control', 'no-store']
          ],
          ['不设置 Domain 属性', '解锁失败不泄露文档标题或存在性细节'],
          '已禁用的分享永久不可恢复；已暂停或已过期的分享可由所有者随时撤回。'
        ),
        pairStepZh(
          '无脚本文档渲染',
          '净化 HTML → iframe srcdoc',
          '无脚本内容隔离',
          '净化后的文档 HTML 被放入无脚本 <iframe srcdoc>（sandbox 不含 allow-scripts），正文图片与媒体绑定版本化、限时令牌。',
          '200',
          'HTML shell + <iframe srcdoc>',
          [['Accept', 'text/html'], ['Cookie', 'cairn_share=… (path scoped)']],
          [
            ['Content-Security-Policy', "frame-ancestors 'none'; base-uri 'none'; form-action 'none'"],
            ['X-Content-Type-Options', 'nosniff'],
            ['Referrer-Policy', 'no-referrer']
          ],
          ['iframe srcdoc 无 allow-scripts', '未知或附件二进制禁止内联预览'],
          '分享外壳明确标注只读范围，且绝不链接至管理操作；PDF 与附件强制采用 attachment 下载并附带 sandbox; default-src \'none\'。'
        ),
        pairStepZh(
          'Sites 双模式隔离',
          '独立域 / 无源 CSP 沙箱',
          '站点主机隔离',
          '配置 CAIRN_SITES_BASE_URL 时站点运行在独立主机名并屏蔽管理路由；未配置时 /s/{siteId}/ 与 /p/{slug} 使用不含 allow-same-origin 的 CSP 沙箱，让站点脚本停留在不透明源。',
          'GET',
          'https://<siteId>.sites.example.com/ 或 /s/{siteId}/',
          [['Host', 'sites.example.com'], ['Cookie', 'cairn_public_<siteId>=… (scoped)']],
          [
            ['Content-Security-Policy', 'sandbox allow-scripts allow-popups allow-popups-to-escape-sandbox; default-src \'self\''],
            ['Content-Security-Policy', '(独立域) default-src \'self\'; base-uri \'none\''],
            ['X-Content-Type-Options', 'nosniff']
          ],
          ['站点域 /v1/* → 404', '站点域 /mcp → 404', '站点域 /pair-web → 404', '站点域 /connect/* → 404'],
          '站点主机同样会剥离管理 Cookie 与 Authorization；SiteCspPolicy 仅允许显式授权的 https:// 源。'
        ),
        pairStepZh(
          '响应级隔离收尾',
          '附件与 PDF 强制下载',
          '响应级沙箱与查看器',
          '附件与 PDF 使用强制下载与拒绝一切加载的 CSP；自托管 PDF.js 壳位于 /_viewer/pdf/，通过一次性 MessageChannel 接收字节，避免同源脚本接触原始文件。',
          '200',
          '/share/valley-loop/assets/diagram.pdf',
          [['Accept', 'application/pdf'], ['Cookie', 'cairn_share=… (path scoped)']],
          [
            ['Content-Disposition', 'attachment; filename="diagram.pdf"'],
            ['Content-Security-Policy', "sandbox; default-src 'none'"],
            ['X-Content-Type-Options', 'nosniff'],
            ['Cache-Control', 'no-store'],
            ['Strict-Transport-Security', 'max-age=31536000; includeSubDomains']
          ],
          ['BannedExtensions 阻断 .svg 与可执行文件', 'MessageChannel 一次性传递 PDF 字节'],
          '响应级隔离与路由前置剥离协同生效，确保访客页面不携带管理凭据且无法执行特权脚本。'
        )
      ],
      en: [
        pairStepZh(
          'Strip management credentials',
          'Pre-route visitor sanitization',
          'Management cookie / Authorization strip',
          'When a visitor requests /share/{slug}, /s/{siteId}/, /p/{slug}, or a site host, the server strips management cookies and Authorization before handling the route and recognizes only path-scoped visitor cookies.',
          'GET',
          '/share/valley-loop',
          [['Cookie', 'cairn_session=…; cairn_refresh=…; cairn_csrf=…; cairn_share=…'], ['Authorization', 'Bearer <owner device token>'], ['Sec-Fetch-Site', 'none']],
          [
            ['Cache-Control', 'no-store'],
            ['Referrer-Policy', 'no-referrer'],
            ['X-Content-Type-Options', 'nosniff']
          ],
          ['Cookie: cairn_session / cairn_refresh / cairn_csrf', 'Authorization: Bearer …', 'Management navigation and workspace metadata'],
          'Stripping happens before route handling, so share and site requests can never observe an owner management session.'
        ),
        pairStepZh(
          'Optional passcode & lifecycle check',
          'Share lifecycle enforcement',
          'Passcode · TTL · lifecycle',
          'If the share has a passcode, expiration, or paused/disabled state, verify PBKDF2-SHA256 and lifecycle first, apply auth rate limiting to the unlock POST, then issue only a Path=/share/<slug> scoped cookie.',
          'POST',
          '/share/valley-loop/unlock',
          [['Origin', 'https://cairn.example.com'], ['Content-Type', 'application/x-www-form-urlencoded']],
          [
            ['Set-Cookie', 'cairn_share=…; Path=/share/valley-loop; HttpOnly; Secure; SameSite=Lax'],
            ['Strict-Transport-Security', 'max-age=31536000; includeSubDomains'],
            ['Cache-Control', 'no-store']
          ],
          ['No Domain attribute is set', 'Failed unlocks reveal no title or existence details'],
          'Disabled shares are permanently unrecoverable; paused or expired shares can be withdrawn by the owner at any time.'
        ),
        pairStepZh(
          'Scriptless document rendering',
          'Sanitized HTML → iframe srcdoc',
          'Scriptless content isolation',
          'Sanitized document HTML renders inside a scriptless <iframe srcdoc> whose sandbox omits allow-scripts; inline images and media bind to versioned, time-limited tokens.',
          '200',
          'HTML shell + <iframe srcdoc>',
          [['Accept', 'text/html'], ['Cookie', 'cairn_share=… (path scoped)']],
          [
            ['Content-Security-Policy', "frame-ancestors 'none'; base-uri 'none'; form-action 'none'"],
            ['X-Content-Type-Options', 'nosniff'],
            ['Referrer-Policy', 'no-referrer']
          ],
          ['iframe srcdoc omits allow-scripts', 'Unknown or attachment binaries are never previewed inline'],
          'The share shell labels its read-only scope and never links the mark to management actions; PDFs and attachments force attachment + sandbox; default-src \'none\'.'
        ),
        pairStepZh(
          'Dual-mode Sites isolation',
          'Dedicated host / opaque CSP sandbox',
          'Site-host isolation',
          'With CAIRN_SITES_BASE_URL configured, sites run on a dedicated hostname that blocks management routes; without it, /s/{siteId}/ and /p/{slug} use a CSP sandbox omitting allow-same-origin so site scripts stay in an opaque origin.',
          'GET',
          'https://<siteId>.sites.example.com/ or /s/{siteId}/',
          [['Host', 'sites.example.com'], ['Cookie', 'cairn_public_<siteId>=… (scoped)']],
          [
            ['Content-Security-Policy', 'sandbox allow-scripts allow-popups allow-popups-to-escape-sandbox; default-src \'self\''],
            ['Content-Security-Policy', '(dedicated host) default-src \'self\'; base-uri \'none\''],
            ['X-Content-Type-Options', 'nosniff']
          ],
          ['Site host /v1/* → 404', 'Site host /mcp → 404', 'Site host /pair-web → 404', 'Site host /connect/* → 404'],
          'Management cookies and Authorization are stripped on site hosts too; SiteCspPolicy only permits explicitly approved https:// origins.'
        ),
        pairStepZh(
          'Response-level isolation close',
          'Forced-download attachments & PDFs',
          'Response sandbox & viewer',
          'Attachments and PDFs use forced download and a deny-all CSP. The self-hosted PDF.js shell at /_viewer/pdf/ receives bytes over a one-time MessageChannel so same-origin scripts never touch the raw file.',
          '200',
          '/share/valley-loop/assets/diagram.pdf',
          [['Accept', 'application/pdf'], ['Cookie', 'cairn_share=… (path scoped)']],
          [
            ['Content-Disposition', 'attachment; filename="diagram.pdf"'],
            ['Content-Security-Policy', "sandbox; default-src 'none'"],
            ['X-Content-Type-Options', 'nosniff'],
            ['Cache-Control', 'no-store'],
            ['Strict-Transport-Security', 'max-age=31536000; includeSubDomains']
          ],
          ['BannedExtensions blocks .svg and executables', 'One-time MessageChannel passes PDF bytes'],
          'Response-level isolation and route-level stripping together ensure visitor pages carry no management credentials and cannot execute privileged scripts.'
        )
      ]
    }
  };

  const STEP_KEYS = ['pair-web', 'share-site'];

  let currentLang = 'zh';
  let activeZone = 'loopback';
  let activeMode = 'loopback';
  let activeFlow = 'pair-web';
  let activeStep = 0;
  let playing = false;
  let playTimer = null;
  const PLAY_INTERVAL = 2600;

  function byId(id) { return document.getElementById(id); }

  function make(tag, className, text) {
    const node = document.createElement(tag);
    if (className) node.className = className;
    if (text !== undefined && text !== null) node.textContent = text;
    return node;
  }

  function readSavedLang() {
    try {
      const value = localStorage.getItem(STORAGE_KEY);
      if (value === 'zh' || value === 'en') return value;
    } catch { /* opaque sandbox origins may deny storage */ }
    return 'zh';
  }

  function saveLang(lang) {
    try { localStorage.setItem(STORAGE_KEY, lang); } catch { /* ignore */ }
  }

  function t(key) {
    const table = I18N[currentLang];
    return Object.hasOwn(table, key) ? table[key] : key;
  }

  function zoneData(zone) {
    return ZONES[zone][currentLang];
  }

  function modeData(mode) {
    return MODES[mode][currentLang];
  }

  function flowSteps(flow) {
    return FLOWS[flow][currentLang];
  }

  /* Topology */
  function renderInspector() {
    const data = zoneData(activeZone);
    const zone = ZONES[activeZone];
    const kicker = byId('inspector-kicker');
    const title = byId('inspector-title');
    const sub = byId('inspector-sub');
    const trust = byId('inspector-trust');
    const auth = byId('inspector-auth');
    const rules = byId('inspector-rules');
    const threats = byId('inspector-threats');
    const routes = byId('inspector-routes');
    const ids = byId('inspector-ids');
    if (!title) return;

    if (kicker) kicker.textContent = t('inspector.kickerPrefix') + ' ' + zone.num + ' / 04';
    title.textContent = data.name;
    if (sub) sub.textContent = data.sub;
    if (trust) trust.textContent = data.trust;
    if (auth) auth.textContent = data.auth;

    if (rules) {
      rules.textContent = '';
      data.rules.forEach(item => rules.appendChild(make('li', '', item)));
    }
    if (threats) {
      threats.textContent = '';
      data.threats.forEach(item => threats.appendChild(make('li', '', item)));
    }
    if (routes) {
      routes.textContent = '';
      data.routes.forEach(([code, desc]) => {
        const li = make('li');
        li.appendChild(make('code', 'route-code', code));
        li.appendChild(make('span', 'route-desc', desc));
        routes.appendChild(li);
      });
    }
    if (ids) {
      ids.textContent = '';
      data.ids.forEach(item => ids.appendChild(make('li', '', item)));
    }

    document.querySelectorAll('[data-zone-node]').forEach(node => {
      const zoneKey = node.getAttribute('data-zone-node');
      if (!ZONES[zoneKey]) return;
      const active = zoneKey === activeZone;
      node.setAttribute('aria-pressed', active ? 'true' : 'false');
      node.setAttribute('aria-label', ZONES[zoneKey][currentLang].name + ' · ' + zoneKey);
    });
  }

  function announceZone() {
    const status = byId('zone-status');
    if (!status) return;
    status.textContent = t('inspector.zoneChanged').replace('{zone}', zoneData(activeZone).name);
  }

  function setZone(zone, focusNode) {
    if (!ZONES[zone]) return;
    activeZone = zone;
    const layout = byId('topology-layout');
    if (layout) layout.setAttribute('data-active-zone', zone);
    document.querySelectorAll('[data-zone]').forEach(btn => {
      btn.setAttribute('aria-pressed', btn.getAttribute('data-zone') === zone ? 'true' : 'false');
    });
    renderInspector();
    announceZone();
    if (focusNode) {
      const node = document.querySelector('.topo-node[data-zone-node="' + zone + '"]');
      if (node) node.focus();
    }
  }

  function initTopology() {
    document.querySelectorAll('[data-zone]').forEach(btn => {
      btn.addEventListener('click', () => setZone(btn.getAttribute('data-zone')));
      btn.addEventListener('keydown', event => {
        if (event.key !== 'ArrowRight' && event.key !== 'ArrowLeft' && event.key !== 'ArrowDown' && event.key !== 'ArrowUp' && event.key !== 'Home' && event.key !== 'End') return;
        event.preventDefault();
        const order = ['loopback', 'public', 'visitor', 'clients'];
        const current = order.indexOf(activeZone);
        let next = current;
        if (event.key === 'ArrowRight' || event.key === 'ArrowDown') next = (current + 1) % order.length;
        else if (event.key === 'ArrowLeft' || event.key === 'ArrowUp') next = (current - 1 + order.length) % order.length;
        else if (event.key === 'Home') next = 0;
        else if (event.key === 'End') next = order.length - 1;
        setZone(order[next]);
        const nextBtn = document.querySelector('.zone-tab[data-zone="' + order[next] + '"]');
        if (nextBtn) nextBtn.focus();
      });
    });

    document.querySelectorAll('[data-zone-node]').forEach(node => {
      const zone = node.getAttribute('data-zone-node');
      node.addEventListener('click', () => setZone(zone));
      node.addEventListener('focus', () => {
        if (activeZone !== zone) setZone(zone);
      });
      node.addEventListener('keydown', event => {
        if (event.key === 'Enter' || event.key === ' ') {
          event.preventDefault();
          setZone(zone);
          return;
        }
        if (event.key !== 'ArrowRight' && event.key !== 'ArrowLeft' && event.key !== 'ArrowDown' && event.key !== 'ArrowUp') return;
        event.preventDefault();
        const order = ['loopback', 'public', 'visitor', 'clients'];
        const index = order.indexOf(zone);
        const delta = event.key === 'ArrowRight' || event.key === 'ArrowDown' ? 1 : -1;
        const nextZone = order[(index + delta + order.length) % order.length];
        setZone(nextZone);
        const nextNode = document.querySelector('.topo-node[data-zone-node="' + nextZone + '"]');
        if (nextNode) nextNode.focus();
      });
    });
  }

  /* Simulator */
  function renderCode(codeEl, raw) {
    codeEl.textContent = '';
    raw.split('\n').forEach(line => {
      const span = make('span', 'code-line');
      if (line.startsWith('#')) {
        span.className = 'tok-comment';
        span.textContent = line;
        codeEl.appendChild(span);
        codeEl.appendChild(document.createTextNode('\n'));
        return;
      }
      const eq = line.indexOf('=');
      if (eq > 0) {
        span.appendChild(make('span', 'tok-key', line.slice(0, eq)));
        span.appendChild(make('span', 'tok-eq', '='));
        span.appendChild(make('span', 'tok-val', line.slice(eq + 1)));
      } else {
        span.textContent = line;
      }
      codeEl.appendChild(span);
      codeEl.appendChild(document.createTextNode('\n'));
    });
  }

  function clearCopyStatus() {
    const status = byId('sim-copy-status');
    const btn = byId('sim-copy');
    if (status) {
      status.textContent = '';
      status.removeAttribute('data-state');
    }
    if (btn) btn.classList.remove('is-copied');
  }

  function renderSimulator() {
    const data = modeData(activeMode);
    const summary = byId('sim-summary');
    const codeLabel = byId('sim-code-label');
    const note = byId('sim-note');
    const codeEl = byId('sim-code');
    const body = byId('sim-matrix-body');
    if (summary) summary.textContent = data.summary;
    if (codeLabel) codeLabel.textContent = data.name;
    if (note) note.textContent = data.note;
    if (codeEl) renderCode(codeEl, data.code);

    document.querySelectorAll('[data-mode]').forEach(btn => {
      btn.setAttribute('aria-pressed', btn.getAttribute('data-mode') === activeMode ? 'true' : 'false');
    });

    if (!body) return;
    const colLabels = [t('sim.colDimension'), t('sim.colStatus'), t('sim.colPolicy')];
    body.textContent = '';
    data.rows.forEach(row => {
      const tr = make('tr');
      const tdDim = make('td');
      tdDim.setAttribute('data-label', colLabels[0]);
      tdDim.appendChild(make('span', 'matrix-dim', row.dim));

      const tdStatus = make('td');
      tdStatus.setAttribute('data-label', colLabels[1]);
      const badge = make('span', 'badge badge-' + row.type);
      badge.innerHTML = iconSvg(BADGE_ICONS[row.type] || 'info');
      badge.appendChild(make('span', '', row.badge));
      tdStatus.appendChild(badge);

      const tdPolicy = make('td');
      tdPolicy.setAttribute('data-label', colLabels[2]);
      tdPolicy.textContent = row.detail;

      tr.appendChild(tdDim);
      tr.appendChild(tdStatus);
      tr.appendChild(tdPolicy);
      body.appendChild(tr);
    });
  }

  function setMode(mode) {
    if (!MODES[mode]) return;
    activeMode = mode;
    clearCopyStatus();
    renderSimulator();
    const status = byId('sim-status');
    if (status) status.textContent = t('sim.modeChanged').replace('{mode}', modeData(mode).name);
  }

  async function copyText(text) {
    if (navigator.clipboard && window.isSecureContext) {
      try {
        await navigator.clipboard.writeText(text);
        return true;
      } catch { /* fall through to legacy path */ }
    }
    try {
      const helper = document.createElement('textarea');
      helper.value = text;
      helper.setAttribute('readonly', '');
      helper.className = 'copy-helper';
      document.body.appendChild(helper);
      helper.select();
      const ok = typeof document.execCommand === 'function' && document.execCommand('copy');
      helper.remove();
      if (ok) return true;
    } catch { /* ignore */ }
    return false;
  }

  function selectCodeText() {
    const codeEl = byId('sim-code');
    if (!codeEl) return;
    try {
      const selection = window.getSelection();
      if (!selection) return;
      const range = document.createRange();
      range.selectNodeContents(codeEl);
      selection.removeAllRanges();
      selection.addRange(range);
    } catch { /* ignore */ }
  }

  function initSimulator() {
    document.querySelectorAll('[data-mode]').forEach(btn => {
      btn.addEventListener('click', () => setMode(btn.getAttribute('data-mode')));
      btn.addEventListener('keydown', event => {
        if (event.key !== 'ArrowRight' && event.key !== 'ArrowLeft' && event.key !== 'Home' && event.key !== 'End') return;
        event.preventDefault();
        const index = MODE_ORDER.indexOf(activeMode);
        let next = index;
        if (event.key === 'ArrowRight') next = (index + 1) % MODE_ORDER.length;
        else if (event.key === 'ArrowLeft') next = (index - 1 + MODE_ORDER.length) % MODE_ORDER.length;
        else if (event.key === 'Home') next = 0;
        else if (event.key === 'End') next = MODE_ORDER.length - 1;
        const nextMode = MODE_ORDER[next];
        setMode(nextMode);
        const nextBtn = document.querySelector('.mode-tab[data-mode="' + nextMode + '"]');
        if (nextBtn) nextBtn.focus();
      });
    });

    const copyBtn = byId('sim-copy');
    if (copyBtn) {
      copyBtn.addEventListener('click', async () => {
        const text = modeData(activeMode).code;
        const status = byId('sim-copy-status');
        const ok = await copyText(text);
        if (status) {
          status.textContent = ok ? t('sim.copied') : t('sim.copyFailed');
          status.setAttribute('data-state', ok ? 'ok' : 'error');
        }
        copyBtn.classList.toggle('is-copied', ok);
        if (!ok) selectCodeText();
      });
    }
  }

  /* Pipeline */
  function renderStepList() {
    const list = byId('step-list');
    if (!list) return;
    const currentFocus = document.activeElement;
    const shouldRestoreFocus = !!(currentFocus && currentFocus.classList && currentFocus.classList.contains('step-btn'));
    const focusedIndex = shouldRestoreFocus ? currentFocus.getAttribute('data-step-index') : null;
    const steps = flowSteps(activeFlow);
    list.textContent = '';
    steps.forEach((step, index) => {
      const li = make('li', 'step-item');
      const btn = make('button', 'step-btn');
      btn.type = 'button';
      btn.setAttribute('data-step-index', String(index));
      if (index === activeStep) {
        btn.classList.add('is-active');
        btn.setAttribute('aria-current', 'step');
      }
      if (index < activeStep) btn.classList.add('is-done');

      btn.appendChild(make('span', 'step-num', String(index + 1).padStart(2, '0')));
      const check = make('span', 'step-check');
      check.innerHTML = iconSvg('check');
      btn.appendChild(check);
      const copy = make('span', 'step-copy');
      copy.appendChild(make('strong', '', step.title));
      copy.appendChild(make('small', '', step.summary));
      btn.appendChild(copy);

      btn.setAttribute('aria-label', t('pipe.stepStatus').replace('{current}', String(index + 1)).replace('{total}', String(steps.length)).replace('{title}', step.title));
      btn.addEventListener('click', () => {
        stopAutoplay();
        setStep(index, false);
      });
      li.appendChild(btn);
      list.appendChild(li);
    });
    if (focusedIndex !== null) {
      const activeBtn = list.querySelector('.step-btn[data-step-index="' + focusedIndex + '"]');
      if (activeBtn) activeBtn.focus();
    }
  }

  function renderHeaderList(container, headers) {
    if (!container) return;
    container.textContent = '';
    headers.forEach(([name, value]) => {
      const li = make('li', 'header-row');
      li.appendChild(make('code', 'header-name', name));
      li.appendChild(make('span', 'header-value', value));
      container.appendChild(li);
    });
  }

  function renderGate() {
    const step = flowSteps(activeFlow)[activeStep];
    if (!step) return;
    const consoleEl = byId('gate-console');
    if (consoleEl) consoleEl.setAttribute('data-active-step', String(activeStep));

    const badge = byId('gate-badge');
    const flowEl = byId('gate-flow');
    const title = byId('gate-title');
    const action = byId('gate-action');
    const method = byId('gate-method');
    const path = byId('gate-path');
    const note = byId('gate-note');
    const stripped = byId('gate-stripped');
    const reqHeaders = byId('gate-req-headers');
    const respHeaders = byId('gate-resp-headers');

    if (badge) badge.textContent = t('pipe.gatePrefix') + ' ' + String(activeStep + 1).padStart(2, '0') + ' / ' + String(flowSteps(activeFlow).length).padStart(2, '0');
    if (flowEl) flowEl.textContent = FLOWS[activeFlow].code;
    if (title) title.textContent = step.title;
    if (action) action.textContent = step.action;
    if (method) method.textContent = step.method;
    if (path) path.textContent = step.path;
    if (note) note.textContent = step.note;
    renderHeaderList(reqHeaders, step.reqHeaders);
    renderHeaderList(respHeaders, step.respHeaders);
    if (stripped) {
      stripped.textContent = '';
      step.stripped.forEach(item => {
        const li = make('li');
        li.innerHTML = iconSvg('layers');
        li.appendChild(make('span', '', item));
        stripped.appendChild(li);
      });
    }
    updateControls();
    announceStep();
  }

  function announceStep() {
    const status = byId('pipeline-status');
    if (!status) return;
    const step = flowSteps(activeFlow)[activeStep];
    if (!step) return;
    const steps = flowSteps(activeFlow);
    status.textContent = t('pipe.stepStatus')
      .replace('{current}', String(activeStep + 1))
      .replace('{total}', String(steps.length))
      .replace('{title}', step.title);
  }

  function updateControls() {
    const steps = flowSteps(activeFlow);
    const prev = byId('pipe-prev');
    const next = byId('pipe-next');
    const play = byId('pipe-play');
    const playLabel = byId('pipe-play-label');
    if (prev) prev.disabled = activeStep <= 0;
    if (next) next.disabled = activeStep >= steps.length - 1;
    if (play) play.setAttribute('aria-pressed', playing ? 'true' : 'false');
    if (playLabel) playLabel.textContent = playing ? t('pipe.pause') : t('pipe.autoPlay');
  }

  function setStep(index, stopPlay) {
    const steps = flowSteps(activeFlow);
    if (index < 0 || index >= steps.length) return;
    if (stopPlay) stopAutoplay();
    activeStep = index;
    renderStepList();
    renderGate();
  }

  function setFlow(flow) {
    if (!FLOWS[flow]) return;
    stopAutoplay();
    activeFlow = flow;
    activeStep = 0;
    document.querySelectorAll('.flow-btn[data-flow]').forEach(btn => {
      btn.setAttribute('aria-pressed', btn.getAttribute('data-flow') === flow ? 'true' : 'false');
    });
    renderStepList();
    renderGate();
  }

  function stopAutoplay() {
    if (playTimer !== null) {
      window.clearInterval(playTimer);
      playTimer = null;
    }
    if (playing) {
      playing = false;
      updateControls();
    }
  }

  function startAutoplay() {
    const steps = flowSteps(activeFlow);
    if (activeStep >= steps.length - 1) {
      setStep(0, false);
    }
    playing = true;
    if (playTimer !== null) window.clearInterval(playTimer);
    playTimer = window.setInterval(() => {
      const total = flowSteps(activeFlow).length;
      if (activeStep >= total - 1) {
        stopAutoplay();
        const status = byId('pipeline-status');
        if (status) status.textContent = t('pipe.autoStopped');
        return;
      }
      setStep(activeStep + 1, false);
    }, PLAY_INTERVAL);
    updateControls();
  }

  function initPipeline() {
    document.querySelectorAll('.flow-btn[data-flow]').forEach(btn => {
      btn.addEventListener('click', () => setFlow(btn.getAttribute('data-flow')));
    });

    const prev = byId('pipe-prev');
    const next = byId('pipe-next');
    const play = byId('pipe-play');
    if (prev) prev.addEventListener('click', () => { stopAutoplay(); setStep(activeStep - 1, false); });
    if (next) next.addEventListener('click', () => { stopAutoplay(); setStep(activeStep + 1, false); });
    if (play) {
      play.addEventListener('click', () => {
        if (playing) stopAutoplay();
        else startAutoplay();
      });
    }
    document.addEventListener('visibilitychange', () => {
      if (document.hidden && playing) stopAutoplay();
    });
  }

  /* Language */
  function applyLang(lang) {
    currentLang = lang === 'en' ? 'en' : 'zh';
    const table = I18N[currentLang];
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

    document.querySelectorAll('[data-lang]').forEach(btn => {
      btn.setAttribute('aria-pressed', btn.getAttribute('data-lang') === currentLang ? 'true' : 'false');
    });

    const toggle = document.querySelector('.menu-toggle');
    if (toggle) {
      const expanded = toggle.getAttribute('aria-expanded') === 'true';
      toggle.setAttribute('aria-label', table[expanded ? 'nav.closeMenu' : 'nav.openMenu']);
    }

    clearCopyStatus();
    renderInspector();
    renderSimulator();
    renderStepList();
    renderGate();
  }

  /* Mobile menu */
  function initMobileMenu() {
    const toggle = document.querySelector('.menu-toggle');
    const drawer = byId('mobile-nav');
    if (!toggle || !drawer) return;

    function setOpen(open, restoreFocus) {
      toggle.setAttribute('aria-expanded', open ? 'true' : 'false');
      toggle.setAttribute('aria-label', t(open ? 'nav.closeMenu' : 'nav.openMenu'));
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
    document.querySelectorAll('[data-lang]').forEach(btn => {
      btn.addEventListener('click', () => {
        const lang = btn.getAttribute('data-lang') === 'en' ? 'en' : 'zh';
        if (lang === currentLang) return;
        saveLang(lang);
        applyLang(lang);
      });
    });

    initMobileMenu();
    initTopology();
    initSimulator();
    initPipeline();
    applyLang(readSavedLang());
  }

  if (document.readyState === 'loading') {
    document.addEventListener('DOMContentLoaded', init);
  } else {
    init();
  }
})();
