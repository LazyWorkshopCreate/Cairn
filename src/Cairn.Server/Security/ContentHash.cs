using System.Security.Cryptography;
using System.Text;

namespace Cairn.Server.Security;

internal static class ContentHash
{
    internal static string Sha256Hex(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
