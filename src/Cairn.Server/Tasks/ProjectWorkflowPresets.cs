namespace Cairn.Server.Tasks;

public static class ProjectWorkflowPresets
{
    public const string DefaultFourStateKey = "default-4state";
    public const string StrictFourStateKey = "strict-4state";
    public const string DevReviewSixStateKey = "dev-review-6state";

    private static readonly string[] AnyWriter = ["any_writer"];
    private static readonly string[] ProjectOwnerOnly = ["project_owner"];

    public static readonly WorkflowDefinition DefaultFourState = new(
        SchemaVersion: 1,
        InitialStatus: "todo",
        States:
        [
            new("todo", "待办", "todo", "gray", 10),
            new("in_progress", "进行中", "in_progress", "blue", 20),
            new("done", "已完成", "done", "green", 30),
            new("canceled", "已取消", "canceled", "gray", 40)
        ],
        Transitions:
        [
            new("todo", "in_progress", false, AnyWriter, "开始处理"),
            new("todo", "done", false, AnyWriter, "标记完成"),
            new("todo", "canceled", true, AnyWriter, "取消任务"),
            new("in_progress", "todo", false, AnyWriter, "退回待办"),
            new("in_progress", "done", false, AnyWriter, "标记完成"),
            new("in_progress", "canceled", true, AnyWriter, "取消任务"),
            new("done", "in_progress", false, AnyWriter, "重新打开"),
            new("done", "todo", false, AnyWriter, "重开至待办"),
            new("canceled", "in_progress", false, AnyWriter, "重新打开"),
            new("canceled", "todo", false, AnyWriter, "重开至待办")
        ]);

    public static readonly WorkflowDefinition StrictFourState = new(
        SchemaVersion: 1,
        InitialStatus: "todo",
        States:
        [
            new("todo", "待办", "todo", "gray", 10),
            new("in_progress", "进行中", "in_progress", "blue", 20),
            new("done", "已完成", "done", "green", 30),
            new("canceled", "已取消", "canceled", "gray", 40)
        ],
        Transitions:
        [
            new("todo", "in_progress", false, AnyWriter, "开始处理"),
            new("todo", "canceled", true, AnyWriter, "取消任务"),
            new("in_progress", "todo", true, AnyWriter, "退回待办"),
            new("in_progress", "done", false, AnyWriter, "标记完成"),
            new("in_progress", "canceled", true, AnyWriter, "取消任务"),
            new("done", "in_progress", true, ProjectOwnerOnly, "重新打开"),
            new("canceled", "todo", true, ProjectOwnerOnly, "重新打开")
        ]);

    public static readonly WorkflowDefinition DevReviewSixState = new(
        SchemaVersion: 1,
        InitialStatus: "todo",
        States:
        [
            new("todo", "待办", "todo", "gray", 10),
            new("in_progress", "进行中", "in_progress", "blue", 20),
            new("blocked", "阻塞中", "in_progress", "red", 25),
            new("in_review", "待评审", "in_progress", "amber", 30),
            new("testing", "测试中", "in_progress", "purple", 40),
            new("done", "已完成", "done", "green", 50),
            new("canceled", "已取消", "canceled", "gray", 60)
        ],
        Transitions:
        [
            new("todo", "in_progress", false, AnyWriter, "开始处理"),
            new("todo", "canceled", true, AnyWriter, "取消任务"),
            new("in_progress", "in_review", false, AnyWriter, "提交评审"),
            new("in_progress", "blocked", true, AnyWriter, "标记阻塞"),
            new("in_progress", "todo", false, AnyWriter, "退回待办"),
            new("in_progress", "canceled", true, AnyWriter, "取消任务"),
            new("blocked", "in_progress", false, AnyWriter, "解除阻塞"),
            new("blocked", "canceled", true, ProjectOwnerOnly, "取消任务"),
            new("in_review", "testing", false, AnyWriter, "评审通过"),
            new("in_review", "in_progress", true, AnyWriter, "打回修改"),
            new("testing", "done", false, ProjectOwnerOnly, "验收完成"),
            new("testing", "in_progress", true, AnyWriter, "测试打回"),
            new("done", "in_progress", true, ProjectOwnerOnly, "重新打开"),
            new("canceled", "todo", true, ProjectOwnerOnly, "重新打开")
        ]);

    public static readonly WorkflowPresetInfo[] All =
    [
        new(DefaultFourStateKey, "标准四态（默认）", "兼容既有四态自由流转：待办、进行中、已完成、已取消；取消任务需填原因。", DefaultFourState),
        new(StrictFourStateKey, "规范四态（防跳步）", "禁止从待办直接跳过进行中完成；退回、取消与重开须填原因，仅项目所有者可重开。", StrictFourState),
        new(DevReviewSixStateKey, "研发交付流程", "待办 → 进行中 → 待评审 → 测试中 → 已完成，支持阻塞态与打回附言，验收完成与重开限项目所有者。", DevReviewSixState)
    ];

    public static WorkflowPresetInfo? TryGet(string? presetKey) =>
        string.IsNullOrWhiteSpace(presetKey)
            ? null
            : All.FirstOrDefault(p => string.Equals(p.Key, presetKey.Trim(), StringComparison.Ordinal));
}
