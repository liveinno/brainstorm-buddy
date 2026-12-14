using BrainstormBuddy.Ai;

namespace BrainstormBuddy;

/// <summary>One bubble and at most one karaoke entry per in-flight reply. All UI writes are ordered on the same dispatcher.</summary>
internal sealed class LiveAnswerPreview : IAnswerPreview, IDisposable
{
    private readonly OverlayWindow _overlay;
    private readonly KaraokeWindow? _karaoke;
    private readonly QaPair _pair;
    private readonly AnswerPreviewFilter _filter;
    private readonly StreamTextRate _rate = new();
    private readonly CancellationToken _ct;
    private readonly Func<bool>? _viewed;
    private int _line;
    private bool _visible;
    private bool _finished;

    public LiveAnswerPreview(OverlayWindow overlay, KaraokeWindow? karaoke, QaPair pair, CancellationToken ct, Func<bool>? viewed = null)
    {
        _overlay = overlay; _karaoke = karaoke; _pair = pair; _ct = ct;
        _viewed = viewed;
        _filter = new AnswerPreviewFilter(delta =>
        {
            var rate = _rate.Observe(delta.Length);
            _overlay.Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_finished || _ct.IsCancellationRequested || _pair.Status != QaStatus.Sending) return;
                _visible = true;
                if (rate.HasValue) _pair.GenerationRate = rate.Value;
                _overlay.ShowPreviewDelta(_pair, delta);
                if (_karaoke == null || _viewed?.Invoke() == false) return;
                if (_line == 0) _line = _karaoke.BeginStreamLine("answer");
                _karaoke.AppendToStreamLine(_line, delta);
            }));
        });
    }

    public void Append(string delta) => _filter.Append(delta);
    public void Reset()
    {
        _filter.Reset();
        _rate.Reset();
        _overlay.Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_finished) return;
            _pair.GenerationRate = 0;
            if (_visible && _pair.Status == QaStatus.Sending) _pair.Answer = "";
            _visible = false;
            DropLine();
        }));
    }

    public void Finish(string? answer, string? karaokeAnswer = null) => _overlay.Dispatcher.Invoke(() =>
    {
        if (_finished) return;
        _finished = true;
        _pair.GenerationRate = 0;
        var text = karaokeAnswer ?? answer;
        if (string.IsNullOrWhiteSpace(text) || _ct.IsCancellationRequested || _viewed?.Invoke() == false) { DropLine(); return; }
        if (_line != 0) _karaoke?.EndStreamLine(_line, text);
        else _karaoke?.PushLine("answer", text);
        _line = 0;
    });

    private void DropLine()
    {
        if (_line != 0) _karaoke?.DropStreamLine(_line);
        _line = 0;
    }
    public void Dispose() => Finish(null);
}
