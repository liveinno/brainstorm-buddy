using BrainstormBuddy.Ai;
using BrainstormBuddy.Config;

namespace BrainstormBuddy;

public partial class App
{
    internal sealed record ScenarioAgentTurn(AgentOrchestrator Runner, string ScenarioId, AgentConfig[] Roles,
        string Text, string Profile, object HistoryEpoch, long? JournalGeneration, string? MeetingKey, CancellationToken Epoch);

    private sealed class ScenarioAgentEpoch : IDisposable
    {
        private readonly CancellationTokenSource _source = new();
        internal CancellationToken Token { get; }

        internal ScenarioAgentEpoch() => Token = _source.Token;
        public void Dispose()
        {
            _source.Cancel();
            _source.Dispose();
        }
    }

    private ScenarioAgentEpoch _roleEpoch = new();

    private void CancelScenarioAgentTurns() => Interlocked.Exchange(ref _roleEpoch, new()).Dispose();

    private ScenarioAgentTurn? CaptureScenarioAgentTurn(string text)
    {
        if (!Config.MultiAgent.Enabled) return null;
        if (!Dispatcher.CheckAccess()) return Dispatcher.Invoke(() => CaptureScenarioAgentTurn(text));
        if (Orchestrator is not { } runner) return null;
        var roles = runner.SnapshotRoles();
        if (roles.Length == 0) return null;
        lock (_threadSwapLock)
        {
            return new(runner, Config.MultiAgent.ActiveScenarioId, roles, text, Config.MultiAgent.UserProfile.FormatForPrompt(),
                Volatile.Read(ref _conversationHistory), MeetingJournal?.ThreadGeneration, MeetingSpendKey, Volatile.Read(ref _roleEpoch).Token);
        }
    }

    private void StartScenarioAgents(QaPair pair, ScenarioAgentTurn? turn, CancellationToken requestAbort, CancellationToken lifetime)
    {
        if (turn == null || turn.Epoch.IsCancellationRequested || requestAbort.IsCancellationRequested || lifetime.IsCancellationRequested) return;
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.InvokeAsync(() => StartScenarioAgents(pair, turn, requestAbort, lifetime));
            return;
        }
        if (!IsCurrentScenario(turn) || !IsCurrentScenarioThread(turn) || _overlay?.History.Contains(pair) != true) return;

        // Capture the role provider and model at dispatch, not when a speech turn queues.
        // The original tokens survive disposal of the foreground request's linked CTS.
        var model = Config.Api.ChatModel;
        _ = RunSpecialistsAsync();

        async Task RunSpecialistsAsync()
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(requestAbort, lifetime, turn.Epoch);
            var roles = turn.Runner.ActiveScenario?.Agents;
            if (roles == null || stop.IsCancellationRequested) return;
            var tasks = turn.Roles.Where(role => roles.Any(a => a.Id == role.Id && a.Enabled)).Select(RunSpecialistAsync);
            await Task.WhenAll(tasks).ConfigureAwait(false);

            async Task RunSpecialistAsync(AgentConfig role)
            {
                try
                {
                    var reply = await turn.Runner.AskAgentAsync(role, turn.Text, turn.Profile, model, stop.Token).ConfigureAwait(false);
                    await Dispatcher.InvokeAsync(() => PublishScenarioAgentReply(pair, turn, role, reply, stop.Token));
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) { Logger.Warn($"Specialist {role.Id} failed: {ex.GetType().Name}", "Agent"); }
            }
        }
    }

    private bool IsCurrentScenario(ScenarioAgentTurn turn) => !_shuttingDown && !Config.Ui.LlmDisabled
        && Config.MultiAgent.Enabled && Config.MultiAgent.ActiveScenarioId == turn.ScenarioId && !turn.Epoch.IsCancellationRequested;

    // First journal/memory allocation doesn't change the logical thread. The journal generation
    // also detects a swap before a loader has replaced the UI/history list.
    private bool IsCurrentScenarioThread(ScenarioAgentTurn turn) =>
        ReferenceEquals(turn.HistoryEpoch, Volatile.Read(ref _conversationHistory))
        && turn.JournalGeneration == MeetingJournal?.ThreadGeneration
        && (turn.MeetingKey == null || turn.MeetingKey == MeetingSpendKey);

    private void PublishScenarioAgentReply(QaPair pair, ScenarioAgentTurn turn, AgentConfig role, AgentResponse reply, CancellationToken ct)
    {
        lock (_threadSwapLock)
        {
            var sameThread = IsCurrentScenarioThread(turn);
            if (reply.PromptTokens > 0 || reply.CompletionTokens > 0 || !ct.IsCancellationRequested && reply.Error == null)
                AccountUsage(new AskResult(reply.Text, reply.PromptTokens, reply.CompletionTokens, reply.PromptTokens + reply.CompletionTokens),
                    background: !sameThread, meetingKey: sameThread ? MeetingSpendKey : turn.MeetingKey);

            if (ct.IsCancellationRequested || !sameThread || !IsCurrentScenario(turn)
                || turn.Runner.ActiveScenario?.Agents.Any(a => a.Id == role.Id && a.Enabled) != true
                || _overlay?.History.Contains(pair) != true) return;
            if (reply.Error != null || reply.IsSilent || string.IsNullOrWhiteSpace(reply.Text)) return;
            pair.SpecialistReplies.Add(reply);
            AppendJournalWithMemory("answer", $"{reply.AgentName}: {reply.Text}", source: "specialist", suppressVoiceEcho: true);
        }
    }
}
