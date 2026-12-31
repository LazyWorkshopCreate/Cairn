# Cairn 文档索引

[个人机密库使用与恢复](guides/personal-vault.md) · 启用、私有笔记关联、后台摘要、Agent 与 CLI 批量管理、加密备份与换机（随 v0.1.0-rc.4 发布，CLI 管理随 v0.1.0-rc.5 发布）

## 开发与协作指南

| 文档 | 适用对象与用途 |
| --- | --- |
| [Coding Agent 协作与文档治理指南](guides/coding-agent-guide.md) | AgentDeliveryWorkflow 用户级接入与验证、指令优先级、语言与编码铁律、目录结构与 6 项隐蔽耦合保护红线、文档全生命周期、分层验证矩阵与 PostgreSQL 18 后端测试环境 |
| [Cairn 视觉识别与图标规范](guides/visual-identity/README.md) | 路标石与桌面、浏览器图标 · [工作台界面规范](guides/visual-identity/interface.md) · [离线视觉手册](guides/visual-identity/index.html) · [设计变量](guides/visual-identity/tokens.css) |
| [工作台交互设计稿](guides/visual-identity/workbench/README.md) | [打开离线原型](guides/visual-identity/workbench/index.html) · 默认采用 A 合并侧栏，知识库可切换至 B 分栏速览。详见已归档[需求文档](archive/202612/features/workbench-ui-redesign/02-需求文档.md) |
| [Agent 全局规则（`AGENTS.md`）](../AGENTS.md) | 仓库级强制工程规则（纯英文）：产品隔离标识、公网配对准入与单用户安全不变量、预览/分享/`Sites` 隔离边界、文档治理与弹窗规范、验证与提交纪律 |
| [公开仓库同步规则与来源](guides/public-repository-sync.md) | 开源仓快照同步策略、版本来源提交映射、公开适配项与验证边界 |
| [贡献指南](../CONTRIBUTING.md) | 分支与提交规范、跨栈本地构建校验命令、编码红线与 PR 提交要求 |
| [Cairn 桌面客户端](../desktop/README.md) | 桌面配对、离线恢复、Linux 构建与验收 |
| [Cairn CLI](../cli/README.md) | CLI 配对、命令与原生离线包构建 |
| [Cairn Agent Skill](../skills/cairn/SKILL.md) | Agent 接入与知识、任务、站点和分享的操作指南 |

## 核心架构规范

| 文档 | 内容摘要 |
| --- | --- |
| [01 · 系统总览、产品边界与共存隔离规范](architecture/01-overview-and-boundaries.md) | 系统总览（本地/局域网/公网反代）、多个人空间与三级知识分享（整库/子页/单篇 `/share/{slug}`）、完整 `Sites` 静态站点能力、两级任务与单用户语义、`/mcp` 个人令牌、非目标边界及全套隔离标识 |
| [02 · 认证模型、一次性配对协议与 OIDC 登录](architecture/02-pairing-auth-and-oidc.md) | 全路由默认鉴权与公网配对准入强制基线（HTTPS/HSTS/限流/统一 `404`）、转发头前连接判定、回环 `Host:Port` + 全局防伪、单事务 `pairing_code` 与 `/pair-web#k=...`、访客 `/share/{slug}` 与 `Sites` 隔离矩阵、`CanonicalOriginResolver`、控制面 IPC 与一致性 `backup/restore`、`PersonalOidc` 首绑锁定 |
| [03 · 跨平台打包、便携 PostgreSQL 与预览/站点/分享隔离方案](architecture/03-packaging-and-platforms.md) | PostgreSQL 18 依赖清单与固定 `initdb` 参数、`server.json` 端口/实例 ID 持久化、工作台四类响应沙箱与 `/_viewer/pdf/`、`/share/{slug}` 无脚本 `srcdoc` 隔离、`Sites` 双模式自适应隔离（单域 `/s/{siteId}/` 沙箱 vs `sites.*`/`*.sites.*`）、三端安装器权限及公网反代模板 |

## 在途功能专题与架构决策约定

- **功能专题四文档包（`docs/features/<slug>/`）**：
  - 仅在 `docs/features/<slug>/` 维护真实在途或待发版的中大型专题（`01-调研报告.md`、`02-需求文档.md`、`03-技术设计文档.md`、`04-切片实现计划.md`，可选附 `05-验收记录.md`），并在本索引列出真实状态。
  - 个人机密库（P1–P7 及条目停用与零明文版本比较随 v0.1.0-rc.4 发布，P8 Agent 与 CLI 管理随 v0.1.0-rc.5 发布） · [01 调研](features/personal-vault/01-调研报告.md) · [02 需求](features/personal-vault/02-需求文档.md) · [03 设计](features/personal-vault/03-技术设计文档.md) · [04 切片计划](features/personal-vault/04-切片实现计划.md)
  - 部署和构建验证入口见[打包与平台方案](architecture/03-packaging-and-platforms.md#部署入口与构建验收)，候选版本说明见 [v0.1.0-rc.5 发布说明](releases/v0.1.0-rc.5.md)、[v0.1.0-rc.4 发布说明](releases/v0.1.0-rc.4.md)、[v0.1.0-rc.3 发布说明](releases/v0.1.0-rc.3.md)、[v0.1.0-rc.2 发布说明](releases/v0.1.0-rc.2.md) 与 [v0.1.0-rc.1 发布说明](releases/v0.1.0-rc.1.md)。
  - 已完成专题过程文档（含初始迁移路线、`oidc-and-third-party-auth`、`workbench-ui-redesign`、`workbench-indexing-and-search-efficiency`）均已按月归档至 `docs/archive/202612/features/`。
- **架构决策记录（`docs/adr/NNNN-<slug>.md`）**：
  - 记录不可变核心决策（随演进补充），永久保留在 `docs/adr/` 不参与归档迁移。
- **编译期硬耦合资源保护**：
  - 嵌入服务端的 `src/Cairn.Server/Mcp/CairnAccessPolicy.md`、内置 Agent 规则模板文档及逐字校验的 `skills/cairn/SKILL.md` 策略段落严禁随意移动或改名。

## 归档与零断链治理

- **按月归档（保留 `git log --follow`）**：已交付、被替代或已取消的专题过程文档、阶段评审与历史月度发布验收报告，须在提炼沉淀长期结论后通过 `git mv` 迁入 `docs/archive/YYYYMM/features/`、`docs/archive/YYYYMM/reviews/` 或 `deploy/archive/YYYYMM/`，严禁直接删除；归档目录内不设维护型 `README.md`。
- **零断链自动化门禁**：任何文档新增、提级或归档后，必须刷新活跃区与归档区相对链接，并执行 [check_docs_links.py](../scripts/check_docs_links.py)（`--include-archive`）与 [test_check_docs_links.py](../scripts/test_check_docs_links.py) 确保全仓 0 断链。
