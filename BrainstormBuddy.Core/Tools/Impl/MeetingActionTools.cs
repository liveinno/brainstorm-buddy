using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BrainstormBuddy.Tools.Host;

namespace BrainstormBuddy.Tools.Impl;

public interface IMeetingActions
{
    Task StartFreshAsync(bool newThread, CancellationToken ct);
    Task<string> PrepareExportAsync(bool minutes, CancellationToken ct);
}

public sealed class MeetingActionTool : BuddyToolBase
{
    private readonly IMeetingActions _host;
    private readonly FileRootsGuard _roots;
    private readonly IBuddyFileShell _shell;
    private readonly string _action;
    private MeetingActionTool(string action, string description, IMeetingActions host, FileRootsGuard roots, IBuddyFileShell shell)
        : base("meeting." + action, "meeting_" + action, description, BuddyToolGroup.BuddyWindow, BuddyToolRisk.High,
            action.StartsWith("export_", StringComparison.Ordinal) ? Schema(new JsonObject {
                ["folder"] = Prop("string", "Existing permitted destination folder. Defaults to the current workspace."),
                ["show_folder"] = Prop("boolean", "Open the exported file's folder in Explorer (default true).") }) : Schema(new JsonObject()), requiresConfirmation: true)
        => (_host, _roots, _shell, _action) = (host, roots, shell, action);

    public static void Register(IBuddyToolCatalog catalog, IMeetingActions host, FileRootsGuard roots, IBuddyFileShell shell)
    {
        catalog.Register(new MeetingActionTool("clear_history", "Clear the visible chat and its live context. Saved meetings and facts are not deleted.", host, roots, shell));
        catalog.Register(new MeetingActionTool("new_thread", "Start a new empty thread in the current space. Keep the previous meeting.", host, roots, shell));
        catalog.Register(new MeetingActionTool("export_transcript", "Export the current meeting transcript as a new text file and show it in Explorer.", host, roots, shell));
        catalog.Register(new MeetingActionTool("export_minutes", "Generate AI meeting minutes from the current transcript, save a new text file and show it in Explorer.", host, roots, shell));
    }

    public override async Task<BuddyToolResult> ExecuteAsync(JsonElement arguments, BuddyToolContext context, CancellationToken ct)
    {
        if (_action is "clear_history" or "new_thread")
        {
            await _host.StartFreshAsync(_action == "new_thread", ct).ConfigureAwait(false);
            return BuddyToolResult.Success(new JsonObject { ["status"] = _action == "new_thread" ? "new thread started" : "visible history cleared" });
        }
        var folder = GetString(arguments, "folder") ?? context.SpaceWorkspacePath ?? _roots.CurrentRoots.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(folder) || !Path.IsPathFullyQualified(folder))
            return InvalidArgs("Select an existing permitted folder using its absolute path.");
        var name = $"{(_action == "export_minutes" ? "minutes" : "transcript")}-{DateTime.Now:yyyy-MM-dd_HH-mm-ss}-{Guid.NewGuid():N}.txt";
        var target = Path.Combine(folder, name);
        if (!SpaceToolPolicy.TryResolveWithWorkspace(_roots, target, context.SpaceWorkspacePath, out var path, out var why))
            return SafetyDenied("path-outside-roots", why, FileRootsSettingsTarget);
        if (!Directory.Exists(Path.GetDirectoryName(path))) return InvalidArgs("The destination folder does not exist.");
        var text = await _host.PrepareExportAsync(_action == "export_minutes", ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(text)) return Fail("empty-transcript", "No meeting transcript is available to export.");
        ct.ThrowIfCancellationRequested();
        if (!SpaceToolPolicy.TryResolveWithWorkspace(_roots, target, context.SpaceWorkspacePath, out var checkedPath, out why) || checkedPath != path)
            return SafetyDenied("path-changed", "The destination folder changed before export.");
        await using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        await using (var writer = new StreamWriter(file, Encoding.UTF8))
            await writer.WriteAsync(text.AsMemory(), ct).ConfigureAwait(false);
        var reveal = GetBool(arguments, "show_folder", true);
        if (reveal)
        {
            try { await _shell.OpenInExplorerAsync(path, ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // The file already exists. Do not invite a second paid generation to retry the reveal.
                return BuddyToolResult.Success(new JsonObject { ["path"] = path, ["shown_in_explorer"] = false,
                    ["note"] = "Saved. Open the destination folder manually." });
            }
        }
        return BuddyToolResult.Success(new JsonObject { ["path"] = path, ["shown_in_explorer"] = reveal });
    }
}

/// <summary>Переименование текущего чат-треда (thread.rename / thread_rename,
/// BB-2.77): ручной титул вместо авто-титула. Read-обёртка над
/// IBuddyHostActions.RenameThreadAsync — low risk, без подтверждения.</summary>
public sealed class ThreadRenameTool : BuddyToolBase
{
    private const int MaxTitleChars = 140;
    private readonly IBuddyHostActions _host;

    public ThreadRenameTool(IBuddyHostActions host) : base(
        "thread.rename", "thread_rename",
        "Rename the current chat thread. Use when the user asks to name or rename this conversation, or when the accumulated topic deserves a better title than the automatic one.",
        BuddyToolGroup.MemoryMeetings, BuddyToolRisk.Low,
        Schema(new JsonObject
        {
            ["title"] = Prop("string", "New thread title, 1-140 characters."),
        }, "title"))
        => _host = host;

    public override async Task<BuddyToolResult> ExecuteAsync(
        JsonElement arguments, BuddyToolContext context, CancellationToken ct)
    {
        var title = GetString(arguments, "title")?.Trim();
        if (string.IsNullOrEmpty(title) || title.Length > MaxTitleChars)
            return InvalidArgs($"Provide a title (1-{MaxTitleChars} characters).");
        try
        {
            var state = await _host.RenameThreadAsync(title, ct).ConfigureAwait(false);
            return BuddyToolResult.Success(new JsonObject { ["status"] = state });
        }
        catch (OperationCanceledException) { throw; }
        catch (NotSupportedException)
        {
            return UnavailableResult("thread_rename is unavailable: the host does not support renaming threads.");
        }
        catch (Exception ex)
        {
            return Fail("rename-failed", ex.Message);
        }
    }
}
