namespace Cairn.Server.Identity;

internal sealed class UserDisplayName
{
    public Guid Id { get; init; }
    public required string DisplayName { get; init; }
}

internal static class UserDisplayNames
{
    internal const string Unknown = "未知用户";
    internal const string Deleted = "已删除用户";
    internal const string Unassigned = "未分配";

    internal static IQueryable<UserDisplayName> WithDisplayNames(this IQueryable<LocalOwner> users) =>
        users.Select(user => new UserDisplayName
        {
            Id = user.Id,
            DisplayName = LocalOwner.Name
        });
}
