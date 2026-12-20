# 工作流与设置

- 使用 `cairn workflows <project>` 读取 `GET /v1/projects/{projectId}/workflow`。保存完整定义前先调用 `POST .../workflow/validate`。使用 `PUT .../workflow` 保存完整定义，或用 `PATCH .../workflow/transitions` 更新流转。基于当前工作流版本提交。
- `cairn agent-rules get workspace|project|site <id>` 读取资源规则。使用响应 ETag 和 `cairn agent-rules set <kind> <id> <file> --if-match <ETag>` 保存规则。
- 所有者可在工作台选择默认工作空间及管理授权。CLI 设备可以通过 `cairn auth logout` 撤销自身。
