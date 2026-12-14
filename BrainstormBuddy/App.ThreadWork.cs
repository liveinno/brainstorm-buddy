using System.IO;
using BrainstormBuddy.Transcription;
using BrainstormBuddy.Memory;
using System.Collections.Concurrent;

namespace BrainstormBuddy;

public partial class App
{
    internal ThreadWorkTracker ThreadWork { get; } = new();
    private readonly AsyncLocal<OwnedTurn?> _turnOwner = new();
    private readonly ConcurrentDictionary<OwnedTurn, byte> _preparingTurns = new();
    internal string? BoundJournalId => _turnOwner.Value is { } t ? t.Id : MeetingJournal?.CurrentId;
    internal long? BoundMemoryMeetingId => _turnOwner.Value is { } t ? t.Meeting : _currentMemoryMeetingId;
    internal long? BoundProjectId => _turnOwner.Value is { } t ? t.Project : ActiveSpaceProjectId;

    private void RequireViewedTurn()
    {
        if (_turnOwner.Value is { Viewed: false })
            throw new InvalidOperationException(UiText.Tr("Это действие меняет открытый тред. Вернитесь в исходный тред.", "This action changes the open thread. Reopen the originating thread."));
    }

    private sealed class OwnedTurn(App app, string id, long? meeting, long? project, OwnedTurn? previous) : IDisposable
    {
        public readonly string Id = id;
        public readonly long? Meeting = meeting;
        public long? Project = project;
        public readonly BrainstormBuddy.Context.MeetingContextManager? History = app._meetingContext;
        public readonly TaskCompletionSource Prepared = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Viewed => app.MeetingJournal?.CurrentId == Id;
        public bool Success;
        public void Ready()
        {
            if (Prepared.TrySetResult()) app._preparingTurns.TryRemove(this, out _);
        }
        public void Dispose()
        {
            Ready();
            app._turnOwner.Value = previous;
            app.ThreadWork.Finish(Id, Success, Viewed);
        }
    }

    private OwnedTurn? BindOwnerTurn()
    {
        lock (_threadSwapLock)
        {
            if (MeetingJournal is not { } journal) return null;
            var id = journal.EnsureCurrentMeeting();
            if (_currentMemoryMeetingId is long mid && journal.CurrentPath is { } path)
                _memoryStore?.BindWritableMeetingJournal(mid, path);
            var turn = new OwnedTurn(this, id, _currentMemoryMeetingId, ActiveSpaceProjectId, _turnOwner.Value);
            _turnOwner.Value = turn;
            _preparingTurns.TryAdd(turn, 0);
            ThreadWork.Start(id);
            return turn;
        }
    }

    // Only the short context-assembly phase uses the live draft/attachment selection.
    // A click to switch never waits for the LLM, approval, or tool execution.
    private Task WaitForChatPreparationAsync() => _preparingTurns.IsEmpty ? Task.CompletedTask :
        Task.WhenAll(_preparingTurns.Keys.Where(t => t.Viewed).Select(t => t.Prepared.Task));

    private void OnThreadActivityChanged(string id)
    {
        if (_shuttingDown || Dispatcher.HasShutdownStarted) return;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            _meetingHistoryWindow?.RefreshWorkBadge(id);
            _ = RefreshOverlaySpaceStateAsync();
        }));
    }

    private void AppendOwnedResult(OwnedTurn owner, string text, IReadOnlyList<string>? sources = null)
    {
        if (MeetingJournal?.TryAppendTo(owner.Id, "answer", text, source: "main", sourceDetails: sources) != true)
            throw new IOException("The originating thread is no longer writable.");
        if (owner.Meeting is long mid && _memoryStore is { } store && store.GetMeeting(mid)?.WriteMemory == true)
            store.AppendSegment(new MemorySegment { MeetingId = mid, Role = "answer", Text = text });
    }
}
