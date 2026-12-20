# 软件发布、分析与模板

- 用 `cairn releases <project>` 查询软件发布。使用 `/v1/projects/{scope}/software-releases/{releaseId}/results` 读取发布结果。站点版本操作见 [站点与分享](04-sites-and-sharing.md)。
- 用 `cairn analytics <project> catalog` 获取报表字段，再用 `reports` 或 `dashboards` 列出保存的视图。使用 `/v1/projects/{scope}/analytics/reports/{reportId}/run` 运行报表，使用 `reports/drilldown` 钻取明细。
- 用 `cairn agent-rules templates list` 收集可用的规则模板。使用 `get` 查看模板正文及 ETag，确认适用资源类型后写入资源级规则。
