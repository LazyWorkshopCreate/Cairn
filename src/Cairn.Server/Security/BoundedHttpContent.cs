namespace Cairn.Server.Security;

internal static class BoundedHttpContent
{
    internal static async Task<byte[]?> ReadAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        if (content.Headers.ContentLength > maxBytes) return null;
        await using var stream = await content.ReadAsStreamAsync(ct);
        using var result = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            var count = await stream.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, maxBytes + 1 - (int)result.Length)), ct);
            if (count == 0) return result.ToArray();
            result.Write(buffer, 0, count);
            if (result.Length > maxBytes) return null;
        }
    }
}
