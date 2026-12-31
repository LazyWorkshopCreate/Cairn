# 公开仓库同步规则与来源

公开仓库为 `LazyWorkshopCreate/Cairn`。参照同组织开源项目的汇总快照规范，按版本顺序从私有源仓库的固定 tag 生成单提交快照，每个发布候选（RC）对应一个汇总提交及同名 tag；不导入私有提交历史，不移动已发布的公开 tag，不同步尚未发行的 `main` 改动。

| 公开版本 | 私有来源提交 |
| --- | --- |
| `v0.1.0-rc.1` | `3ed763d184f9b8af7cce8a864e971cdf4e385c78` |
| `v0.1.0-rc.2` | `f1cbc74fd6e9b6138732287f4652f6864ae23e88` |
| `v0.1.0-rc.3` | `7a33f3b847ced260c61cd7243af6fe68fabc1767` |
| `v0.1.0-rc.4` | `fb86b066b412b589aab65a0b412a40e83278251a` |
| `v0.1.0-rc.5` | `63bd60a94c1d357fdae38bd686dfeb5a8e65e43e` |

## 公开适配

- 产品代码（`src/`、`tests/`、`web/`、`viewer/`、`desktop/`、`cli/`、`skills/`、`deploy/`）、配置示例、核心架构文档与发布说明均严格来自对应来源 tag；文档中的私有仓库链接统一替换为 `LazyWorkshopCreate/Cairn`。
- 根目录开源门面文件（[LICENSE](../../LICENSE)、[CONTRIBUTING.md](../../CONTRIBUTING.md)、英文 [README.md](../../README.md) 与中文 [README.zh-CN.md](../../README.zh-CN.md)）面向开源读者维护，并在[文档断链校验脚本](../../scripts/check_docs_links.py)与[协作指南](coding-agent-guide.md)中同步覆盖。
- [.github/workflows/release.yml](../../.github/workflows/release.yml) 在 `prepare` 作业增加了公开仓限定条件（`github.repository == 'LazyWorkshopCreate/Cairn' && !github.event.repository.private`），保留基于 GitHub 托管 Runner 的 `CI`、`Cairn Skill packages`、`Release` 与 [.github/workflows/pages.yml](../../.github/workflows/pages.yml)（`Deploy Landing Page`）流水线。
- 不导入工作区中的未跟踪文件、`.env`、`.local/`、`TestResults/`、私钥或本地构建产物。

## 验证边界

推送前在隔离快照目录执行：与来源 tag 的逐文件差异比对、私有仓库标识与敏感信息排查、`git diff --check`、`scripts/check_docs_links.py --include-archive`、`scripts/test_check_docs_links.py`、`scripts/test_packaging_scripts.py` 及发布版本号元数据一致性核对。推送后的跨平台 `CI`、5 平台打包、统一 `SHA256SUMS` 与 GitHub Pre-release 发布结果以公开仓库对应 tag 的 GitHub Actions 运行记录为准；流水线通过不代表已完成物理机安装器签名/公证或真实生产环境部署验收。
