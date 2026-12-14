using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace BrainstormBuddy.WebSearch;

/// <summary>
/// Local Windows Credential Manager entries, one per profile and exact XMLStock service.
/// The app profile, export, and browser/MCP vault see neither user ID nor key.
/// </summary>
public sealed class XmlStockCredentialStore(Func<string> dataDir)
{
    private const uint GenericType = 1;
    private const uint PersistLocalMachine = 2; // Same Windows user on this machine, including later logon sessions.
    private const int NotFound = 1168;
    private const int MaxBlobSize = 2560; // CRED_MAX_CREDENTIAL_BLOB_SIZE, on all supported Windows versions.
    private const int BlobSignature = 0x53584242; // BBXS, little endian.
    private const int SignatureSize = sizeof(int);
    private const int HeaderSize = SignatureSize + 16;

    public bool Has(XmlStockService service) => GetAccountScope(service) != null;

    /// <summary>Read only the local connection revision without materializing the user ID or key.</summary>
    public string? GetAccountScope(XmlStockService service) => Read(service, includeCredentials: false, out _);

    public bool TryGet(XmlStockService service, [NotNullWhen(true)] out XmlStockCredentials? credentials)
        => TryGet(service, out credentials, out _);

    /// <summary>Returns an opaque, service-bound revision for cache/approval scope. It changes on every replacement.</summary>
    public bool TryGet(XmlStockService service, [NotNullWhen(true)] out XmlStockCredentials? credentials,
        [NotNullWhen(true)] out string? accountScope)
    {
        accountScope = Read(service, includeCredentials: true, out credentials);
        return accountScope != null && credentials != null;
    }

    public bool Matches(XmlStockService service, XmlStockCredentials candidate) => TryGet(service, out var stored) &&
        string.Equals(stored.User, candidate.User, StringComparison.Ordinal) &&
        string.Equals(stored.Key, candidate.Key, StringComparison.Ordinal);

    private string? Read(XmlStockService service, bool includeCredentials, out XmlStockCredentials? credentials)
    {
        credentials = null;
        if (!OperatingSystem.IsWindows() || !Enum.IsDefined(service)) return null;
        if (!CredRead(Target(service), GenericType, 0, out var ptr)) return null;
        try
        {
            var stored = Marshal.PtrToStructure<NativeCredential>(ptr);
            if (stored.BlobSize is < HeaderSize + 3 or > MaxBlobSize || stored.Blob == 0 ||
                Marshal.ReadInt32(stored.Blob) != BlobSignature) return null;
            var revision = Marshal.PtrToStructure<Guid>(stored.Blob + SignatureSize);
            if (revision == Guid.Empty) return null;
            if (!includeCredentials) return revision.ToString("N");
            var bytes = new byte[stored.BlobSize - HeaderSize];
            try
            {
                Marshal.Copy(stored.Blob + HeaderSize, bytes, 0, bytes.Length);
                var separator = Array.IndexOf(bytes, (byte)0);
                if (separator <= 0 || separator == bytes.Length - 1) return null;
                return XmlStockCredentials.TryCreate(Encoding.UTF8.GetString(bytes, 0, separator),
                    Encoding.UTF8.GetString(bytes, separator + 1, bytes.Length - separator - 1), out credentials)
                    ? revision.ToString("N") : null;
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        finally { CredFree(ptr); }
    }

    public void Save(XmlStockService service, XmlStockCredentials credentials)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        EnsureWindows();
        var userLength = Encoding.UTF8.GetByteCount(credentials.User);
        var keyLength = Encoding.UTF8.GetByteCount(credentials.Key);
        var size = HeaderSize + userLength + 1 + keyLength;
        if (size > MaxBlobSize) throw new ArgumentException("XMLStock credentials exceed the Windows store limit.");
        var target = Marshal.StringToCoTaskMemUni(Target(service));
        try
        {
            var bytes = new byte[size];
            try
            {
                BinaryPrimitives.WriteInt32LittleEndian(bytes, BlobSignature);
                Guid.NewGuid().TryWriteBytes(bytes.AsSpan(SignatureSize));
                Encoding.UTF8.GetBytes(credentials.User, bytes.AsSpan(HeaderSize, userLength));
                Encoding.UTF8.GetBytes(credentials.Key, bytes.AsSpan(HeaderSize + userLength + 1, keyLength));
                var pin = GCHandle.Alloc(bytes, GCHandleType.Pinned);
                try
                {
                    var entry = new NativeCredential
                    {
                        Type = GenericType, TargetName = target, Persist = PersistLocalMachine,
                        Blob = pin.AddrOfPinnedObject(), BlobSize = bytes.Length
                    };
                    if (!CredWrite(ref entry, 0))
                        throw new Win32Exception(Marshal.GetLastPInvokeError(), "Windows credential write failed.");
                }
                finally { pin.Free(); }
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        finally { Marshal.FreeCoTaskMem(target); }
    }

    public bool Remove(XmlStockService service)
    {
        EnsureWindows();
        if (CredDelete(Target(service), GenericType, 0)) return true;
        var error = Marshal.GetLastPInvokeError();
        return error == NotFound ? false : throw new Win32Exception(error, "Windows credential delete failed.");
    }

    private string Target(XmlStockService service)
    {
        var suffix = service switch
        {
            XmlStockService.Google => "google",
            XmlStockService.YandexLive => "yandex-live",
            XmlStockService.YandexProxy => "yandex-proxy",
            XmlStockService.Wordstat => "wordstat",
            _ => throw new ArgumentOutOfRangeException(nameof(service))
        };
        var profile = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataDir())).ToUpperInvariant();
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(profile)));
        return $"BrainstormBuddy/XmlStock/v1/{digest}/{suffix}";
    }

    private static void EnsureWindows()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("XMLStock credential storage requires Windows.");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeCredential
    {
        public uint Flags, Type;
        public nint TargetName, Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public int BlobSize;
        public nint Blob;
        public uint Persist, AttributeCount;
        public nint Attributes, TargetAlias, UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredRead(string target, uint type, uint flags, out nint credential);

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredWrite(ref NativeCredential credential, uint flags);

    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredDelete(string target, uint type, uint flags);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern void CredFree(nint credential);
}
