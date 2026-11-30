using System.Text.Json;
using System.Text.Json.Nodes;
using BrainstormBuddy.Tools.Host;

namespace BrainstormBuddy.Tools.Impl;

/// <summary>
/// База desktop_*: availability зависит от BuddyToolsConfig.DesktopObservationEnabled
/// (делегат читается на каждый вызов → горячее обновление) и живости observer.
/// Read-only инструменты — RequiresConfirmation не ставим.
/// </summary>
public abstract class DesktopToolBase : BuddyToolBase
{
    protected readonly IBuddyDesktopObserver Observer;
    private readonly Func<bool> _enabled;

    protected DesktopToolBase(
        IBuddyDesktopObserver observer, Func<bool> enabled,
        string stableId, string name, string description, JsonObject schema)
        : base(stableId, name, description, BuddyToolGroup.DesktopObservation,
            BuddyToolRisk.Low, schema)
    {
        Observer = observer;
        _enabled = enabled;
    }

    public override Task<BuddyToolAvailability> CheckAvailabilityAsync(
        BuddyToolContext context, CancellationToken ct)
        => Task.FromResult(_enabled()
            ? BuddyToolAvailability.Ok
            : BuddyToolAvailability.Unavailable("desktop observation is disabled in settings"));
}

public sealed class DesktopListWindowsTool : DesktopToolBase
{
    public DesktopListWindowsTool(IBuddyDesktopObserver observer, Func<bool> enabled) : base(
        observer, enabled, "desktop.list_windows", "desktop_list_windows",
        "List visible windows on the desktop (title, process, geometry).",
        Schema(new JsonObject
        {
            ["visible_only"] = Prop("boolean", "Only visible windows (default true)."),
        }))
    { }

    public override async Task<BuddyToolResult> ExecuteAsync(
        JsonElement arguments, BuddyToolContext context, CancellationToken ct)
    {
        var visibleOnly = GetBool(arguments, "visible_only", fallback: true);
        IReadOnlyList<BuddyWindowInfo> windows;
        try
        {
            windows = await Observer.ListWindowsAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return Fail("desktop-list-failed", ex.Message);
        }

        var items = new JsonArray();
        foreach (var w in windows)
        {
            if (visibleOnly && !w.IsVisible) continue;
            items.Add(new JsonObject
            {
                ["hwnd"] = w.Hwnd,
                ["title"] = w.Title,
                ["process"] = w.ProcessName,
                ["visible"] = w.IsVisible,
                ["rect"] = w.Rect,
            });
        }
        return BuddyToolResult.Success(new JsonObject
        {
            ["windows"] = items,
            ["returned"] = items.Count,
        });
    }
}

public sealed class DesktopObserveTool : DesktopToolBase
{
    public DesktopObserveTool(IBuddyDesktopObserver observer, Func<bool> enabled) : base(
        observer, enabled, "desktop.observe", "desktop_observe",
        "Observe a window or the screen: UIA tree when available, OCR text as fallback. Untrusted visual data.",
        Schema(new JsonObject
        {
            ["target"] = Prop("string", "Window title/process substring or hwnd; empty = whole screen."),
        }))
    { }

    public override async Task<BuddyToolResult> ExecuteAsync(
        JsonElement arguments, BuddyToolContext context, CancellationToken ct)
    {
        try
        {
            var text = await Observer.ObserveAsync(
                GetString(arguments, "target"), ct).ConfigureAwait(false);
            return BuddyToolResult.Success(new JsonObject
            {
                ["text"] = text,
                ["tainted"] = true,
            });
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return Fail("desktop-observe-failed", ex.Message);
        }
    }
}
