namespace Cairn.Server.Sites;

/// <summary>
/// Seam for independent-connection regression tests: after <see cref="SiteAccessService"/>
/// re-reads every authorization dependency under the site row lock, the write transaction is still
/// open and every lock is held. Tests pause there to prove that revocations through the other ACL
/// writers block until this write commits. Production keeps the default no-op instance.
/// </summary>
public sealed class SiteWriteCheckpoint
{
    internal Func<Guid, CancellationToken, Task>? Probe { get; set; }

    internal Func<Guid, CancellationToken, Task>? DelegationProbe { get; set; }

    internal Task AfterRoleRecheckAsync(Guid siteId, CancellationToken cancellationToken) =>
        Probe is { } probe ? probe(siteId, cancellationToken) : Task.CompletedTask;

    internal Task AfterDelegationRecheckAsync(Guid siteId, CancellationToken cancellationToken) =>
        DelegationProbe is { } probe ? probe(siteId, cancellationToken) : Task.CompletedTask;
}
