using System.Text;

namespace BrainstormBuddy.Ai;

/// <summary>One visible reply; reset on a new provider attempt or tool round. Never feed argument or reasoning deltas.</summary>
public interface IAnswerPreview
{
    void Reset();
    void Append(string delta);
}

/// <summary>Publish ordinary prose immediately. At ambiguous markup, leave the rest to the authoritative final answer.
/// In particular a split &lt;think&gt;, pseudo-tool XML or [[MEMORY_…]] can never flash in either window.</summary>
public sealed class AnswerPreviewFilter(Action<string> show)
{
    private readonly StringBuilder _lead = new(32);
    private bool _started, _hold;
    public void Reset() { _started = _hold = false; _lead.Clear(); }
    public void Append(string delta)
    {
        if (_hold || delta.Length == 0) return;
        var stop = delta.AsSpan().IndexOfAny('<', '[');
        var plain = stop < 0 ? delta : delta[..stop];
        if (!_started)
        {
            _lead.Append(plain);
            if (_lead.Length < 20) { _hold = stop >= 0; return; }
            plain = _lead.ToString();
            _lead.Clear();
            if (LlmAnswerSanitizer.StartsWithReasoning(plain)) { _hold = true; return; }
            _started = true;
        }
        if (plain.Length > 0) show(plain);
        _hold = stop >= 0;
    }
}
