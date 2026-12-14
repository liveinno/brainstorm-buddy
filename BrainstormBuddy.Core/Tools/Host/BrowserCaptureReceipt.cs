using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;

namespace BrainstormBuddy.Tools.Host;

// A path in JSON is not proof of capture. Only the two local capture implementations
// attach bytes to their actual return object. Http relays cannot manufacture this receipt.
internal sealed record BrowserCaptureReceipt(string Path, byte[] Png)
{
    internal string Id { get; } = Guid.NewGuid().ToString("N");
    // Per invocation: the shared relay can serve different spaces concurrently.
    internal static readonly AsyncLocal<string?> Workspace = new();

    internal static async Task<JsonObject> SaveAsync(byte[] png, string dataDir, CancellationToken ct)
    {
        var workspace = Workspace.Value;
        var name = $"browser-{Guid.NewGuid():N}.png";
        var path = System.IO.Path.Combine(workspace ?? dataDir, "shots", name);
        if (workspace != null && !SpaceToolPolicy.TryResolveWithWorkspace(new Impl.FileRootsGuard(static () => []), path, workspace, out path, out var reason))
            throw new IOException(reason);
        // Компонентная проверка: посаженный junction/symlink в shots/ не обходим.
        if (!Memory.Spaces.SpaceWorkspaceResolver.EnsureDirectoryNoReparse(System.IO.Path.GetDirectoryName(path)!))
            throw new IOException("shots directory is not writable (reparse point on path)");
        await using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            await stream.WriteAsync(png, ct).ConfigureAwait(false);
        return Register(new JsonObject { ["ok"] = true, ["screenshot"] = path }, path, png);
    }
    private string? _digest;
    internal string Digest => _digest ??= Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Png));
    private static readonly ConditionalWeakTable<JsonObject, BrowserCaptureReceipt> Receipts = new();
    internal static JsonObject Register(JsonObject response, string path, byte[] png)
    {
        if (png.Length is >= 8 and <= 10_000_000 && png.AsSpan(0,8).SequenceEqual(new byte[]{137,80,78,71,13,10,26,10}))
        {
            var receipt = new BrowserCaptureReceipt(path, png);
            Receipts.Add(response, receipt);
            response["capture_id"] = receipt.Id;
        }
        return response;
    }
    internal static BrowserCaptureReceipt? From(JsonObject? response) =>
        response != null && Receipts.TryGetValue(response, out var capture) ? capture : null;
}
