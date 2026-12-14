using System.Text;

namespace BrainstormBuddy.Voice;

/// <summary>A short cue selected at the current PCM playback position, not at generation time.</summary>
public readonly record struct VoiceParticleCue(
    long Sequence, string Text, double StartMs, double EndMs, double PlayedMs, bool IsLocal)
{
    public VoiceParticleStyle Style { get; init; }
}

/// <summary>Assistant-only caption timeline. The session controller serializes access.</summary>
internal sealed class VoiceParticleTimeline
{
    private const int MaxPhraseChars = 30;
    private const int MaxPhraseWords = 4;
    private const int MaxCloudChars = 8192;
    private const int MaxCloudStreams = 8;
    private const int MaxLocalCues = 512;
    private const int MaxRetired = 24;
    private const int CloudTailFlushMs = 150;
    private const int CloudIdleTimeoutMs = 3000;
    private const int PlaybackStallMs = 500;
    private const double MaxCueMs = 2200;

    // One appearance for the active and queued cues; PCM observations never set it.
    public VoiceParticleStyle Style { get; set; }

    private readonly Queue<VoiceParticleCue> _local = new();
    private readonly List<CloudTrack> _cloud = new();
    private readonly Queue<(string? Response, string? Item)> _retired = new();
    private int? _epoch;
    private static long s_sequence;
    private double _lastPlayed;
    private long _lastProgressAt;
    private long _anonymousMutedUntil;

    private sealed class CloudTrack(string? response, string? item, long now)
    {
        public string? Response = response;
        public string? Item = item;
        public readonly StringBuilder Transcript = new();
        public readonly HashSet<string> EventIds = new(StringComparer.Ordinal);
        public bool Finished;
        public bool GenerationComplete;
        public long LastEventAt = now;
        public long LastTextAt = now;
        public double? PcmStart;
        public double PcmEnd;
        public double NextStart = -1;
        public int Consumed;
        public VoiceParticleCue? Cue;
    }

    public void ObserveAudio(VoiceAudioOutputChunk chunk, VoicePlaybackClock before, VoicePlaybackClock after, long now)
    {
        if (!after.IsAvailable || chunk.SpeechCancellation.IsCancellationRequested) return;
        SyncClock(after, now);
        var start = before.IsAvailable && before.Epoch == after.Epoch ? before.QueuedMs : 0;
        var end = after.QueuedMs;
        if (end <= start) return;

        if (chunk.SpokenText is { Length: > 0 } speech)
        {
            end -= Math.Max(0, chunk.TrailingSilenceMs);
            if (end <= start) return;
            var text = new StringBuilder(speech);
            for (var offset = 0; offset < text.Length;)
            {
                var next = PhraseEnd(text, offset, flush: true);
                var phrase = PhraseText(text, offset, next);
                if (phrase.Length > 0)
                {
                    var cueStart = start + (end - start) * offset / text.Length;
                    var cueEnd = start + (end - start) * next / text.Length;
                    // The native output buffer bounds the queue; cap it defensively as well.
                    if (_local.Count >= MaxLocalCues) _local.Dequeue();
                    _local.Enqueue(new(Interlocked.Increment(ref s_sequence), phrase, cueStart,
                        Math.Min(cueEnd, cueStart + MaxCueMs), 0, IsLocal: true));
                }
                offset = next;
            }
            return;
        }

        // Local silence placeholders have no caption. A cloud stream can deliver its
        // subtitles before OR after the first audio frame; either can open the track.
        if (chunk.SpeechCancellation.CanBeCanceled) return;
        var track = FindOrCreate(chunk.CaptionResponseId ?? chunk.ResponseId, chunk.CaptionItemId ?? chunk.ItemId, now);
        if (track == null) return;
        track.PcmStart ??= start;
        track.PcmEnd = end;
        track.LastEventAt = now;
    }

    public void ObserveTranscript(VoiceTranscriptEvent evt, bool isFinal, VoicePlaybackClock clock, long now)
    {
        if (evt.Role != VoiceTurnRole.Assistant || evt.AudioTranscript is not { } meta || !clock.IsAvailable) return;
        SyncClock(clock, now);
        var track = FindOrCreate(meta.ResponseId, meta.ItemId ?? evt.TurnId, now);
        if (track == null || track.Finished) return;
        if (meta.EventId != null)
        {
            if (track.EventIds.Count < MaxCloudChars && !track.EventIds.Add(meta.EventId)) return;
        }

        var text = evt.Text.AsSpan().TrimStart();
        var snapshot = meta.IsSnapshot || evt.IsFinal || isFinal;
        if (!snapshot)
        {
            // Some gateways resend a growing snapshot on the delta channel.
            snapshot = track.Transcript.Length > 0 && text.Length > track.Transcript.Length
                && StartsWith(text, track.Transcript);
            if (!snapshot && track.Transcript.Length > 0) text = evt.Text.AsSpan();
        }
        if (snapshot && track.Transcript.Length > 0)
        {
            // Replace a snapshot before playback; after display starts, only a
            // suffix after the exact consumed prefix can be new speech.
            if (track.Consumed == 0) track.Transcript.Clear();
            else if (StartsWith(text, track.Transcript)) text = text[track.Transcript.Length..];
            else if (StartsWith(text, track.Transcript, track.Consumed))
            {
                track.Transcript.Length = track.Consumed;
                text = text[track.Consumed..];
            }
            else
            {
                track.Transcript.Length = track.Consumed;
                text = default;
            }
        }
        if (!text.IsEmpty && track.Transcript.Length < MaxCloudChars)
        {
            var length = Math.Min(text.Length, MaxCloudChars - track.Transcript.Length);
            if (length < text.Length && char.IsHighSurrogate(text[length - 1])) length--;
            track.Transcript.Append(text[..length]);
            track.LastTextAt = now;
        }
        track.LastEventAt = now;
        track.Finished = evt.IsFinal || isFinal;
    }

    public void Interrupt(long now)
    {
        _local.Clear();
        foreach (var track in _cloud) Retire(track.Response, track.Item);
        _cloud.Clear();
        _anonymousMutedUntil = now + CloudIdleTimeoutMs;
    }

    public void ObserveBoundary(VoiceCaptionBoundary boundary, VoicePlaybackClock clock, long now)
    {
        if (!clock.IsAvailable) return;
        SyncClock(clock, now);
        if (boundary.Cancelled)
        {
            RetireMatching(boundary.ResponseId, boundary.ItemId, now);
            return;
        }
        foreach (var track in _cloud)
        {
            if (boundary.ItemId != null ? track.Item != boundary.ItemId : track.Response != boundary.ResponseId) continue;
            track.GenerationComplete = true;
        }
    }

    public VoiceParticleCue? Current(VoicePlaybackClock clock, long now)
    {
        if (!clock.IsAvailable) return null;
        SyncClock(clock, now);
        var played = clock.PlayedMs;
        while (_local.TryPeek(out var cue) && played >= cue.EndMs) _local.Dequeue();
        for (var i = _cloud.Count - 1; i >= 0; i--)
        {
            var track = _cloud[i];
            var drained = track.PcmStart.HasValue && played >= track.PcmEnd;
            if ((drained && track.GenerationComplete)
                || ((drained || track.PcmStart == null) && now - track.LastEventAt >= CloudIdleTimeoutMs))
            {
                Retire(track.Response, track.Item);
                _cloud.RemoveAt(i);
            }
        }
        if (now - _lastProgressAt >= PlaybackStallMs || played >= clock.QueuedMs) return null;
        if (_local.TryPeek(out var local) && played >= local.StartMs)
            return local with { PlayedMs = played, Style = Style };

        foreach (var track in _cloud)
        {
            if (track.PcmStart is not { } start || played < start || played >= track.PcmEnd) continue;
            if (track.Cue is { } current && played < current.EndMs)
                return current with { PlayedMs = played, EndMs = Math.Min(current.EndMs, track.PcmEnd), Style = Style };
            track.Cue = null;

            while (track.Consumed < track.Transcript.Length)
            {
                var next = PhraseEnd(track.Transcript, track.Consumed,
                    flush: track.Finished || track.GenerationComplete || now - track.LastTextAt >= CloudTailFlushMs);
                if (next <= track.Consumed) break;

                // The protocol usually supplies no word timings. Estimate within
                // the PCM interval; after a final, distribute only the unshown suffix.
                var cueStart = Math.Max(start, track.NextStart);
                if (cueStart > played) break;
                var remainingChars = track.Transcript.Length - track.Consumed;
                var msPerChar = track.Finished || track.GenerationComplete
                    ? Math.Clamp((track.PcmEnd - cueStart) / remainingChars, 25.0, 220.0)
                    : 72.0;
                // Advance on the estimated speech time even if the visual expires earlier.
                var end = cueStart + Math.Max(260.0, (next - track.Consumed) * msPerChar);
                var offset = track.Consumed;
                track.Consumed = next;
                track.NextStart = end;
                var visibleEnd = Math.Min(end, cueStart + MaxCueMs);
                if (visibleEnd <= played) continue; // never parade a backlog of elapsed words

                var phrase = PhraseText(track.Transcript, offset, next);
                if (phrase.Length == 0) continue;
                var visibleUntil = Math.Min(visibleEnd, track.PcmEnd);
                track.Cue = new(Interlocked.Increment(ref s_sequence), phrase, cueStart, visibleEnd, played, IsLocal: false);
                return track.Cue.Value with { EndMs = visibleUntil, Style = Style };
            }
        }
        return null;
    }

    private void SyncClock(VoicePlaybackClock clock, long now)
    {
        if (_epoch != clock.Epoch)
        {
            if (_epoch.HasValue)
            {
                // Interrupt records cancelled identities explicitly. Discontinuities
                // also discard timed data; they must not resurrect old words.
                _local.Clear();
                foreach (var track in _cloud) Retire(track.Response, track.Item);
                _cloud.Clear();
            }
            _epoch = clock.Epoch;
            _lastPlayed = clock.PlayedMs;
            _lastProgressAt = now;
        }
        else if (clock.PlayedMs > _lastPlayed)
        {
            _lastPlayed = clock.PlayedMs;
            _lastProgressAt = now;
        }
        else if (clock.QueuedMs <= clock.PlayedMs)
            _lastProgressAt = now;
    }

    private CloudTrack? FindOrCreate(string? response, string? item, long now)
    {
        if (response == null && item == null && now < _anonymousMutedUntil) return null;
        foreach (var key in _retired)
            if (MatchesRetired(key, response, item)) return null;

        for (var i = _cloud.Count - 1; i >= 0; i--)
        {
            var track = _cloud[i];
            if (response != null && track.Response != null && response != track.Response) continue;
            if (item != null && track.Item != null && item != track.Item) continue;
            if (track.Response == null && track.Item != null && item == null && response != null) continue;
            track.Response ??= response;
            track.Item ??= item;
            return track;
        }
        if (_cloud.Count == MaxCloudStreams)
        {
            Retire(_cloud[0].Response, _cloud[0].Item);
            _cloud.RemoveAt(0);
        }
        var created = new CloudTrack(response, item, now);
        _cloud.Add(created);
        return created;
    }

    private void RetireMatching(string? response, string? item, long now)
    {
        Retire(response, item);
        for (var i = _cloud.Count - 1; i >= 0; i--)
        {
            var track = _cloud[i];
            if (!MatchesRetired((response, item), track.Response, track.Item) && (response != null || item != null)) continue;
            Retire(track.Response, track.Item);
            _cloud.RemoveAt(i);
        }
        if (response == null && item == null) _anonymousMutedUntil = now + CloudIdleTimeoutMs;
    }

    private void Retire(string? response, string? item)
    {
        if (response == null && item == null) return;
        var entry = (response, item);
        if (_retired.Contains(entry)) return;
        if (_retired.Count == MaxRetired) _retired.Dequeue();
        _retired.Enqueue(entry);
    }

    private static bool MatchesRetired((string? Response, string? Item) key, string? response, string? item)
        => key.Item != null ? key.Item == item || (item == null && response != null && response == key.Response)
            : key.Response != null && key.Response == response;

    private static bool StartsWith(ReadOnlySpan<char> value, StringBuilder prefix, int? prefixLength = null)
    {
        var length = prefixLength ?? prefix.Length;
        if (value.Length < length) return false;
        for (var i = 0; i < length; i++)
            if (value[i] != prefix[i]) return false;
        return true;
    }

    private static int PhraseEnd(StringBuilder text, int offset, bool flush)
    {
        var start = offset;
        while (start < text.Length && char.IsWhiteSpace(text[start])) start++;
        var limit = Math.Min(text.Length, start + MaxPhraseChars);
        var lastSpace = -1;
        var words = 0;
        for (var i = start; i < limit; i++)
        {
            var ch = text[i];
            if (char.IsWhiteSpace(ch) && i > start && !char.IsWhiteSpace(text[i - 1]))
            {
                lastSpace = i;
                if (++words >= MaxPhraseWords) return i;
            }
            if (ch is ('.' or '!' or '?' or '…') && (i + 1 < text.Length ? char.IsWhiteSpace(text[i + 1]) : flush))
                return i + 1;
        }
        if (limit == text.Length) return flush ? limit : offset;
        if (char.IsWhiteSpace(text[limit])) return limit;
        if (lastSpace > start) return lastSpace;
        return char.IsHighSurrogate(text[limit - 1]) ? limit - 1 : limit;
    }

    private static string PhraseText(StringBuilder text, int offset, int end)
    {
        Span<char> normalized = stackalloc char[MaxPhraseChars];
        var length = 0;
        var space = false;
        for (var i = offset; i < end; i++)
        {
            var ch = text[i];
            if (char.IsWhiteSpace(ch)) { space = length > 0; continue; }
            if (char.IsControl(ch)) continue;
            if (space) normalized[length++] = ' ';
            space = false;
            normalized[length++] = ch;
        }
        return new string(normalized[..length]);
    }
}
