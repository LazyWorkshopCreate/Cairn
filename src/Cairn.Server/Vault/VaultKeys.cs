using System.Buffers.Binary;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using Cairn.Server.Hosting;

namespace Cairn.Server.Vault;

// Recovery media contain the fixed header only. Never reuse recovered material for new writes.
internal sealed class VaultKeys(ServerStorage storage, IConfiguration config)
{
    private const int HeaderSize = 72;
    private string Root => Path.GetFullPath(config["CAIRN_VAULT_KEY_DIR"] ?? storage.DataPath + ".vault-keys");
    private string Slot(Guid id) => Path.Combine(Root, $"{id:N}.slot");

    internal void Prepare(VaultState state, string recovery)
    {
        if (!Path.IsPathFullyQualified(recovery) || Inside(recovery, Root) || Inside(Root, storage.DataPath)
            || Inside(Root, storage.BlobPath) || Inside(recovery, storage.DataPath) || Inside(recovery, storage.BlobPath))
            throw new IOException();
        CheckParents(Path.GetDirectoryName(recovery)!);
        CheckParents(Path.GetDirectoryName(Root)!);
        if (!Directory.Exists(Root))
        {
            if (OperatingSystem.IsWindows()) CreateWindowsDirectory(Root);
            else Directory.CreateDirectory(Root, DataDirectory.DirectoryMode);
        }
        Check(Root, true);
        if (state.SlotId == null)
        {
            state.SlotId = Guid.NewGuid();
            state.Generation = checked(state.Generation + 1);
            Span<byte> material = stackalloc byte[HeaderSize];
            state.VaultId.TryWriteBytes(material);
            state.SlotId.Value.TryWriteBytes(material[16..]);
            BinaryPrimitives.WriteInt64BigEndian(material[32..], state.Generation);
            RandomNumberGenerator.Fill(material[40..]);
            try
            {
                state.KeyCheck = SHA256.HashData(material);
                WriteNew(Slot(state.SlotId.Value), material, active: true);
            }
            finally { CryptographicOperations.ZeroMemory(material); }
        }
        using var slot = Open(state);
        slot.Export(recovery);
        using var verified = Read(recovery, state, false);
    }

    internal VaultSlot Open(VaultState state)
    {
        if (Inside(Root, storage.DataPath) || Inside(Root, storage.BlobPath)) throw new IOException();
        CheckParents(Root);
        Check(Root, true);
        return Read(Slot(state.SlotId ?? throw new CryptographicException()), state, true);
    }

    internal static VaultSlot Recovery(string path, VaultState state)
    {
        CheckParents(Path.GetDirectoryName(Path.GetFullPath(path))!);
        return Read(path, state, false);
    }

    private string Journal(Guid vault) => Path.Combine(Root, $"{vault:N}.rotation");

    internal void BeginRotation(VaultState state, VaultState replacement)
    {
        Span<byte> intent = stackalloc byte[32];
        state.SlotId!.Value.TryWriteBytes(intent);
        replacement.SlotId!.Value.TryWriteBytes(intent[16..]);
        WriteNew(Journal(state.VaultId), intent);
    }

    // PostgreSQL commit is the only activation point. A crash before commit discards
    // the uncommitted replacement. A crash after commit retires the old active copy.
    internal void Reconcile(VaultState state)
    {
        var path = Journal(state.VaultId);
        if (!File.Exists(path)) return;
        using var current = Open(state);
        Check(path, false);
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length != 32) throw new CryptographicException();
        var first = new Guid(bytes.AsSpan(0, 16));
        var second = new Guid(bytes.AsSpan(16));
        if (first == second || first != state.SlotId && second != state.SlotId) throw new CryptographicException();
        File.Delete(Slot(first == state.SlotId ? second : first));
        File.Delete(path);
    }

    private static VaultSlot Read(string path, VaultState state, bool active)
    {
        Check(path, false);
        var file = new FileStream(path, FileMode.Open, active ? FileAccess.ReadWrite : FileAccess.Read, FileShare.None);
        var bytes = new byte[HeaderSize];
        try
        {
            file.ReadExactly(bytes);
            // An exported recovery header cannot substitute for the append-only active file.
            if (active ? file.ReadByte() != 0xA5 : file.Length != HeaderSize) throw new CryptographicException();
            if (new Guid(bytes.AsSpan(0, 16)) != state.VaultId || new Guid(bytes.AsSpan(16, 16)) != state.SlotId
                || BinaryPrimitives.ReadInt64BigEndian(bytes.AsSpan(32)) != state.Generation
                || !CryptographicOperations.FixedTimeEquals(SHA256.HashData(bytes), state.KeyCheck))
                throw new CryptographicException();
            return new VaultSlot(file, bytes, state);
        }
        catch
        {
            file.Dispose();
            CryptographicOperations.ZeroMemory(bytes);
            throw;
        }
    }

    private static bool Inside(string path, string parent)
    {
        var relative = Path.GetRelativePath(parent, path);
        return !Path.IsPathFullyQualified(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar);
    }

    private static void CheckParents(string directory)
    {
        for (var current = new DirectoryInfo(directory); current != null; current = current.Parent)
            if (!current.Exists || current.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException();
    }

    private static void Check(string path, bool directory)
    {
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) throw new IOException();
        if (OperatingSystem.IsWindows())
        {
            CheckWindows(path, directory);
        }
        else if (File.GetUnixFileMode(path) != (directory ? DataDirectory.DirectoryMode : DataDirectory.FileMode))
            throw new UnauthorizedAccessException();
    }

    [SupportedOSPlatform("windows")]
    private static void CheckWindows(string path, bool directory)
    {
        FileSystemSecurity acl = directory ? new DirectoryInfo(path).GetAccessControl() : new FileInfo(path).GetAccessControl();
        using var identity = WindowsIdentity.GetCurrent();
        if (!acl.AreAccessRulesProtected || !identity.User!.Equals(acl.GetOwner(typeof(SecurityIdentifier)))
            || acl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
                .Any(rule => !identity.User.Equals(rule.IdentityReference))) throw new UnauthorizedAccessException();
    }

    [SupportedOSPlatform("windows")]
    private static T PrivateAcl<T>() where T : FileSystemSecurity, new()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var acl = new T();
        acl.SetOwner(identity.User!);
        acl.SetAccessRuleProtection(true, false);
        acl.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.FullControl, AccessControlType.Allow));
        return acl;
    }

    [SupportedOSPlatform("windows")]
    private static void CreateWindowsDirectory(string path) =>
        new DirectoryInfo(path).Create(PrivateAcl<DirectorySecurity>());

    internal static void WriteNew(string path, ReadOnlySpan<byte> bytes, bool active = false)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            using (var file = OperatingSystem.IsWindows()
                ? new FileInfo(temp).Create(FileMode.CreateNew, FileSystemRights.FullControl, FileShare.None,
                    4096, FileOptions.WriteThrough, PrivateAcl<FileSecurity>())
                : DataDirectory.CreateFile(temp))
            {
                file.Write(bytes);
                if (active) file.WriteByte(0xA5);
                file.Flush(true);
            }
            Check(temp, false);
            File.Move(temp, path);
        }
        finally { File.Delete(temp); }
    }
}

internal sealed class VaultSlot(FileStream file, byte[] header, VaultState state) : IDisposable
{
    internal void Export(string path) => VaultKeys.WriteNew(path, header);
    public void Dispose()
    {
        CryptographicOperations.ZeroMemory(header);
        file.Dispose();
    }

    // The durable append length is the counter. A failed transaction burns its byte.
    private byte[] Reserve()
    {
        var nonce = new byte[12];
        var next = checked(file.Seek(0, SeekOrigin.End) - header.Length);
        BinaryPrimitives.WriteInt64BigEndian(nonce.AsSpan(4), next);
        file.WriteByte(1);
        file.Flush(true);
        return nonce;
    }

    private byte[] Aad(ItemVersion row, bool wrap)
    {
        var bytes = new byte[wrap ? 65 : 41];
        bytes[0] = wrap ? (byte)2 : (byte)1;
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(1), row.Format);
        state.VaultId.TryWriteBytes(bytes.AsSpan(5));
        row.ItemId.TryWriteBytes(bytes.AsSpan(21));
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(37), row.Version);
        if (wrap)
        {
            row.SlotId.TryWriteBytes(bytes.AsSpan(41));
            BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(57), state.Generation);
        }
        return bytes;
    }

    internal void Seal(ItemVersion row, ReadOnlySpan<byte> data)
    {
        Span<byte> key = stackalloc byte[32];
        RandomNumberGenerator.Fill(key);
        try
        {
            row.SlotId = state.SlotId!.Value;
            row.Nonce = RandomNumberGenerator.GetBytes(12);
            row.Ciphertext = new byte[data.Length];
            row.Tag = new byte[16];
            using var content = new AesGcm(key, 16);
            content.Encrypt(row.Nonce, data, row.Ciphertext, row.Tag, Aad(row, false));
            Wrap(row, key);
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private void Wrap(ItemVersion row, ReadOnlySpan<byte> key)
    {
        row.SlotId = state.SlotId!.Value;
        row.WrapNonce = Reserve();
        row.WrappedKey = new byte[32];
        row.WrapTag = new byte[16];
        using var wrapper = new AesGcm(header.AsSpan(40), 16);
        wrapper.Encrypt(row.WrapNonce, key, row.WrappedKey, row.WrapTag, Aad(row, true));
    }

    internal void Rewrap(ItemVersion row, VaultSlot target)
    {
        Span<byte> key = stackalloc byte[32];
        try
        {
            if (row.SlotId != state.SlotId || row.Format != 1) throw new CryptographicException();
            using var wrapper = new AesGcm(header.AsSpan(40), 16);
            wrapper.Decrypt(row.WrapNonce, row.WrappedKey, row.WrapTag, key, Aad(row, true));
            target.Wrap(row, key);
            CryptographicOperations.ZeroMemory(target.Read(row));
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    internal byte[] Read(ItemVersion row)
    {
        if (row.Format != 1 || row.SlotId != state.SlotId) throw new CryptographicException();
        Span<byte> key = stackalloc byte[32];
        try
        {
            using var wrapper = new AesGcm(header.AsSpan(40), 16);
            wrapper.Decrypt(row.WrapNonce, row.WrappedKey, row.WrapTag, key, Aad(row, true));
            using var content = new AesGcm(key, 16);
            var data = new byte[row.Ciphertext.Length];
            content.Decrypt(row.Nonce, row.Ciphertext, row.Tag, data, Aad(row, false));
            return data;
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }
}
