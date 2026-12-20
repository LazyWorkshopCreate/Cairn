using System.Security.Cryptography;
using System.Text.Json;

namespace Cairn.Server.Indexing;

internal static class ContentExcerptHash
{
    public static string Compute(string title, string excerpt) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new[] { title, excerpt })));
}
