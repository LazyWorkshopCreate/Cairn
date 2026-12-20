namespace Cairn.Server.Mcp;

internal static class CairnAccessPolicy
{
    public const string ReadHint = " Read only what is necessary for the current authorized business task. Stop when sufficient and refuse indiscriminate collection.";
    public const string Heading = "Knowledge access rules\n";
    public static string Rules { get; } = LoadRules();

    private static string LoadRules()
    {
        using var stream = typeof(CairnAccessPolicy).Assembly.GetManifestResourceStream("CairnAccessPolicy.md")
            ?? throw new InvalidOperationException("Knowledge access policy is missing from the application.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Trim();
    }
}
