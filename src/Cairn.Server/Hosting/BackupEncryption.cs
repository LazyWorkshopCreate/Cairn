using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Cairn.Server.Hosting;

internal static class BackupEncryption
{
    private static ReadOnlySpan<byte> Magic => "CAIRN-G1"u8;
    private const int ChunkSize = 1024 * 1024;
    private const int TagSize = 16;
    private const int HeaderSize = 32;

    internal static async Task EncryptAsync(Stream source, Stream target, string passphrase, CancellationToken ct)
    {
        var header = RandomNumberGenerator.GetBytes(HeaderSize);
        Magic.CopyTo(header);
        await target.WriteAsync(header, ct);
        using var aes = CreateCipher(passphrase, header);
        var plain = new byte[ChunkSize];
        var cipher = new byte[ChunkSize];
        var tag = new byte[TagSize];
        var frame = new byte[4];

        for (uint index = 0; ; index = checked(index + 1))
        {
            var length = await ReadBlockAsync(source, plain, ct);
            BinaryPrimitives.WriteInt32BigEndian(frame, length);
            aes.Encrypt(Nonce(header, index), plain.AsSpan(0, length), cipher.AsSpan(0, length), tag, frame);
            await target.WriteAsync(frame, ct);
            await target.WriteAsync(cipher.AsMemory(0, length), ct);
            await target.WriteAsync(tag, ct);
            if (length == 0) break;
        }
    }

    internal static async Task DecryptAsync(Stream source, Stream target, string passphrase, CancellationToken ct)
    {
        var header = new byte[HeaderSize];
        await source.ReadExactlyAsync(header, ct);
        if (!header.AsSpan(0, Magic.Length).SequenceEqual(Magic))
            throw new InvalidDataException("Invalid Cairn encrypted archive.");
        using var aes = CreateCipher(passphrase, header);
        var plain = new byte[ChunkSize];
        var cipher = new byte[ChunkSize];
        var tag = new byte[TagSize];
        var frame = new byte[4];

        for (uint index = 0; ; index = checked(index + 1))
        {
            await source.ReadExactlyAsync(frame, ct);
            var length = BinaryPrimitives.ReadInt32BigEndian(frame);
            if (length is < 0 or > ChunkSize) throw new InvalidDataException("Invalid encrypted archive frame.");
            await source.ReadExactlyAsync(cipher.AsMemory(0, length), ct);
            await source.ReadExactlyAsync(tag, ct);
            aes.Decrypt(Nonce(header, index), cipher.AsSpan(0, length), tag, plain.AsSpan(0, length), frame);
            if (length == 0)
            {
                if (source.ReadByte() != -1) throw new InvalidDataException("Unexpected encrypted archive data.");
                break;
            }
            await target.WriteAsync(plain.AsMemory(0, length), ct);
        }
    }

    internal static bool IsEncrypted(Stream source)
    {
        Span<byte> bytes = stackalloc byte[8];
        var count = source.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
        source.Position = 0;
        return count == bytes.Length && bytes.SequenceEqual(Magic);
    }

    private static AesGcm CreateCipher(string passphrase, byte[] header)
    {
        var key = Rfc2898DeriveBytes.Pbkdf2(passphrase, header.AsSpan(8, 16), 600_000, HashAlgorithmName.SHA256, 32);
        try { return new AesGcm(key, TagSize); }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private static byte[] Nonce(byte[] header, uint index)
    {
        var nonce = new byte[12];
        header.AsSpan(24, 8).CopyTo(nonce);
        BinaryPrimitives.WriteUInt32BigEndian(nonce.AsSpan(8), index);
        return nonce;
    }

    private static async Task<int> ReadBlockAsync(Stream source, byte[] data, CancellationToken ct)
    {
        var count = 0;
        while (count < data.Length)
        {
            var n = await source.ReadAsync(data.AsMemory(count), ct);
            if (n == 0) break;
            count += n;
        }
        return count;
    }
}
