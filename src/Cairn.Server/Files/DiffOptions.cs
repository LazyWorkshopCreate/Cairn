namespace Cairn.Server.Files;

/// <summary>
/// 服务端 DiffPlex 计算与 Patch 响应的有界配置。
/// </summary>
public sealed class DiffOptions
{
    public const string Section = "Diff";

    public long MaxInputBytes { get; set; } = 2L * 1024 * 1024;
    public int MaxLines { get; set; } = 50_000;
    public int TimeoutMs { get; set; } = 1_000;
    public int MaxPatchBytes { get; set; } = 1024 * 1024;
    public int BlockDiffLimit { get; set; } = 2_000;
    public long PlainTextAttachmentMaxBytes { get; set; } = 1024 * 1024;

    public void Validate()
    {
        if (MaxInputBytes < 1 || MaxLines < 1 || TimeoutMs < 1 || MaxPatchBytes < 1
            || BlockDiffLimit < 1 || PlainTextAttachmentMaxBytes < 1)
            throw new InvalidOperationException("Diff configuration contains invalid limits.");
    }
}
