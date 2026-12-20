using Cairn.Server.Workspaces;

namespace Cairn.Server.Discussions;

public enum DiscussionAction
{
    Read,
    Comment,
    EditOwn,
    DeleteOwn,
    ModerateDelete,
    Resolve,
    Reopen,
    Archive,
    Reanchor
}

/// <summary>
/// ADR-0003 A15 / A17 的纯策略：权限分层与状态机集中到一处，便于契约测试，
/// 避免每个 Controller 动作各写一份判定导致口径漂移。
/// </summary>
public static class DiscussionPolicy
{
    public static bool Allowed(Guid? userId, WorkspaceRole role, DiscussionAction action,
        bool isAuthor = false)
    {
        // D2：匿名不读讨论、不写讨论；公开资源也不因 IsPublic 获得评论能力。
        if (userId is null) return false;
        return action switch
        {
            DiscussionAction.Read => role >= WorkspaceRole.ReadOnly,
            // D1：评论写与文件写解耦，已登录且能读即可评论。
            DiscussionAction.Comment => role >= WorkspaceRole.ReadOnly,
            DiscussionAction.EditOwn => role >= WorkspaceRole.ReadOnly && isAuthor,
            DiscussionAction.DeleteOwn => role >= WorkspaceRole.ReadOnly && isAuthor,
            // D4：仅资源管理员（Admin）或所有者（Owner）可治理软删他人评论，且不可编辑他人内容。
            DiscussionAction.ModerateDelete => role >= WorkspaceRole.Admin && !isAuthor,
            DiscussionAction.Resolve => role >= WorkspaceRole.ReadWrite,
            DiscussionAction.Reopen => role >= WorkspaceRole.ReadWrite,
            DiscussionAction.Archive => role >= WorkspaceRole.ReadWrite,
            DiscussionAction.Reanchor => role >= WorkspaceRole.ReadWrite,
            _ => false
        };
    }

    /// <summary>非法流转返回 null，由 Controller 映射为 409 thread_state_conflict。</summary>
    public static DiscussionThreadState? Transition(DiscussionThreadState current, string action) =>
        action switch
        {
            "resolve" when current == DiscussionThreadState.Open => DiscussionThreadState.Resolved,
            "reopen" when current == DiscussionThreadState.Resolved => DiscussionThreadState.Open,
            "archive" when current != DiscussionThreadState.Archived => DiscussionThreadState.Archived,
            _ => null
        };

    /// <summary>纯文本有界校验；返回机器可读错误码或 null。</summary>
    public static string? ValidateBodyText(string? body, DiscussionOptions limits)
    {
        if (string.IsNullOrWhiteSpace(body)) return "comment_body_invalid";
        if (NormalizedTextService.CodePointLength(body) > limits.BodyMaxLength)
            return "comment_body_too_large";
        foreach (var character in body)
        {
            if (char.IsControl(character) && character is not ('\n' or '\t'))
                return "comment_body_invalid";
            if (character is '\u202A' or '\u202B' or '\u202C' or '\u202D' or '\u202E'
                or '\u2066' or '\u2067' or '\u2068' or '\u2069') return "comment_body_invalid";
        }
        return null;
    }
}
