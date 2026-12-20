namespace Cairn.Server.Audit;

[AttributeUsage(AttributeTargets.Method)]
internal sealed class ReadOnlyQueryEndpointAttribute : Attribute;
