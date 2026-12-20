# 任务与工作量

`cairn projects` 返回项目树。用 `cairn tasks <project>` 查询执行项，用 `cairn requirements <project>` 查询需求。两者均可追加资源 UUID 读取详情。用 `cairn workflows <project>` 读取项目状态、流转规则与版本。

- 创建与状态修改使用 `POST /v1/projects/{projectId}/tasks` 和 `PATCH /v1/projects/{projectId}/tasks/{taskId}/state`。先读取任务状态和工作流并保留并发参数。
- 需求子任务保持在需求下的一层；通过需求 API 的 `tasks/attach` 与 `tasks/detach` 操作已有任务。
- `cairn task-attachment --help` 可查看任务附件暂存、读取和取消流程。更新任务时保留仍需关联的附件 ID。
- Story Points 按完成事件结算，逆转由服务端记录。报表可通过分析钻取追踪计入的任务。
