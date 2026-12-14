using System.Buffers;
using System.IO.Compression;
using System.Security.Cryptography;

namespace BrainstormBuddy.Voice.Tts;

// Model and literal data: Silero Team, Silero Models v5_6_ru (CC BY-NC-SA 4.0).
// https://github.com/snakers4/silero-models/tree/e382298387332f2bf461fe6eadfde99104611b0c
// https://creativecommons.org/licenses/by-nc-sa/4.0/
// This adapter repacks native TorchScript records, adds native call bridges, and projects literals to JSON.
internal static partial class SileroV56Assets
{
    public const string ModelId = "silero-v56";
    public const string DirectoryName = ModelId;
    public const string ModelFileName = "v5_6_ru.pt";
    public const long ModelBytes = 147_664_410;
    public const string Sha256 = "04cc9b1d08ce38bcaa9d02c488d80d3e6806d17f7eaa7c95982f36a3cbf50b2e";

    // Bump for any change to the prepared artifacts or cache format.
    private const string AdapterVersion = "1";
    private const string AccentorFile = "accentor.pt";
    private const string HomographFile = "homograph.pt";
    private const string AcousticFile = "acoustic.pt";
    private const string FrontendFile = "frontend.json";
    private const string AcousticMetadataFile = "acoustic.json";
    private const string IntegrityFile = "integrity.sha256";
    private const string PackageRoot = "ru_emph_q_public/";
    private const int BufferSize = 128 * 1024;
    private static readonly byte[] ExpectedSourceHash = Convert.FromHexString(Sha256);
    private static readonly string[] Artifacts = [AccentorFile, HomographFile, AcousticFile, FrontendFile, AcousticMetadataFile];

    /// <summary>Prepare an already downloaded model. Never writes to the source directory.</summary>
    public static string Prepare(string sourcePath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var source = OpenForReading(sourcePath);
        if (source.Length != ModelBytes)
            throw new InvalidDataException($"Wrong size for Silero v5.6 model: expected {ModelBytes} bytes, found {source.Length}.");

        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            // Verify before opening any ZIP, even if a previous call built a cache. Reuse the same
            // read-only handle so a pathname substitution cannot swap the file we just verified.
            if (!Hash(source, buffer, ct).AsSpan().SequenceEqual(ExpectedSourceHash))
                throw new InvalidDataException("Silero v5.6 model does not match the pinned SHA-256.");
            return PrepareVerified(source, buffer, ct);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static string PrepareVerified(FileStream source, byte[] buffer, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var profile = Environment.GetEnvironmentVariable("BUDDY_DATA_DIR");
        if (string.IsNullOrWhiteSpace(profile))
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (string.IsNullOrEmpty(appData))
                throw new IOException("A writable Buddy profile is required to prepare Silero v5.6.");
            profile = Path.Combine(appData, "BrainstormBuddy");
        }
        var root = Path.Combine(Path.GetFullPath(profile), "models", "tts", DirectoryName, "prepared");
        Directory.CreateDirectory(root);
        var cache = Path.Combine(root, $"{Sha256}-adapter-{AdapterVersion}");
        var stage = cache + ".preparing";
        using var cacheLock = AcquireCacheLock(cache + ".lock", ct);

        if (CacheMatches(cache, buffer, ct))
        {
            ct.ThrowIfCancellationRequested();
            TryRemoveStage(stage);
            return cache;
        }

        try
        {
            ct.ThrowIfCancellationRequested();
            // Only the lock holder touches this sibling. A killed process releases its lock;
            // its staging directory is not a cache and can be discarded on restart.
            RemovePath(stage);
            Directory.CreateDirectory(stage);

            source.Position = 0;
            using (var archive = new ZipArchive(source, ZipArchiveMode.Read, leaveOpen: true))
            {
                WriteNativeGraphs(archive, stage, buffer, ct);
                WriteMetadata(archive, stage, ct);
            }
            WriteIntegrity(stage, buffer, ct);

            ct.ThrowIfCancellationRequested();
            // Commit point: the old path was missing or failed validation. Never delete a valid
            // cache. All writers have been flushed and closed before the same-volume rename.
            RemovePath(cache);
            Directory.Move(stage, cache);
            return cache;
        }
        finally
        {
            TryRemoveStage(stage);
        }
    }

    private static bool CacheMatches(string directory, byte[] buffer, CancellationToken ct)
    {
        // The integrity record detects missing or corrupted outputs after an interruption or disk
        // damage. Like the assets it covers, it lives within the local user's trusted profile.
        try
        {
            using var record = OpenForReading(Path.Combine(directory, IntegrityFile));
            if (record.Length != SHA256.HashSizeInBytes * Artifacts.Length)
                return false;
            Span<byte> expected = stackalloc byte[SHA256.HashSizeInBytes];
            foreach (var name in Artifacts)
            {
                ct.ThrowIfCancellationRequested();
                record.ReadExactly(expected);
                using var file = OpenForReading(Path.Combine(directory, name));
                if (file.Length is <= 0 or > ModelBytes || !Hash(file, buffer, ct).AsSpan().SequenceEqual(expected))
                    return false;
            }
            return true;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        catch (EndOfStreamException) { return false; }
    }

    private static void WriteIntegrity(string directory, byte[] buffer, CancellationToken ct)
    {
        using var record = CreateArtifact(directory, IntegrityFile);
        foreach (var name in Artifacts)
        {
            using var file = OpenForReading(Path.Combine(directory, name));
            record.Write(Hash(file, buffer, ct));
        }
        record.Flush(flushToDisk: true);
    }

    private static byte[] Hash(Stream file, byte[] buffer, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var count = file.Read(buffer);
            if (count == 0)
                return hash.GetHashAndReset();
            hash.AppendData(buffer, 0, count);
        }
    }

    private static FileStream OpenForReading(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, FileOptions.SequentialScan);

    private static FileStream CreateArtifact(string directory, string name) =>
        new(Path.Combine(directory, name), FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferSize);

    private static FileStream AcquireCacheLock(string path, CancellationToken ct)
    {
        // Do not unlink the lock file: other processes may already be waiting to open it.
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException ex) when (IsLockContention(ex))
            {
                ct.WaitHandle.WaitOne(100);
            }
        }
    }

    private static bool IsLockContention(IOException ex) => OperatingSystem.IsWindows()
        ? (ex.HResult & 0xffff) is 32 or 33 // ERROR_SHARING_VIOLATION / ERROR_LOCK_VIOLATION
        : ex.HResult == 11; // EAGAIN from .NET's nonblocking file lock on Linux

    private static void RemovePath(string path)
    {
        if (Directory.Exists(path))
            Directory.Delete(path, recursive: true);
        else
            File.Delete(path);
    }

    private static void TryRemoveStage(string path)
    {
        try { RemovePath(path); }
        catch (IOException) { /* Not visible as a cache; retry on the next preparation. */ }
        catch (UnauthorizedAccessException) { }
    }
}
