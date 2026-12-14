using System.Text.Json;
using TorchSharp;
using Graph = TorchSharp.torch.jit.ScriptModule;
using Tensor = TorchSharp.torch.Tensor;

namespace BrainstormBuddy.Voice.Tts;

// Silero Team v5_6_ru model adapter. Model material and adapted graphs: CC BY-NC-SA 4.0.
internal sealed class SileroV56Runtime : IDisposable
{
    private readonly Graph _accent, _homograph, _acoustic;
    private readonly SileroV56StressFrontend _frontend;
    private readonly Dictionary<string, long> _speakers;
    internal long? TensorPayloadBytes { get; }

    internal SileroV56Runtime(string directory, CancellationToken ct)
    {
        using var meta = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(directory, "acoustic.json")));
        var props = meta.RootElement;
        if (props.GetProperty("symbols").GetString() != SileroV56Text.Symbols || !props.GetProperty("emph_pitch").GetBoolean())
            throw new InvalidDataException("Неверный алфавит или режим интонации Silero 5.6.");
        _speakers = props.GetProperty("speaker_to_ids")[0].Deserialize<Dictionary<string, long>>()!;
        try
        {
            _accent = Load("accentor.pt");
            _homograph = Load("homograph.pt");
            _acoustic = Load("acoustic.pt");
            using var noGrad = torch.no_grad();
            using var ok = _homograph.invoke<Scalar>("buddy_unpack");
            if (ok.ToInt64() != 1) throw new InvalidDataException("Не удалось загрузить модель омографов Silero.");
            _frontend = new(_accent, _homograph, Path.Combine(directory, "frontend.json"));
            ct.ThrowIfCancellationRequested();
            TensorPayloadBytes = CountTensorBytes(_accent, _homograph, _acoustic);
        }
        catch { Dispose(); throw; }

        Graph Load(string name)
        {
            ct.ThrowIfCancellationRequested();
            var graph = torch.jit.load(Path.Combine(directory, name), torch.CPU);
            try { graph.eval(); return graph; }
            catch { graph.Dispose(); throw; }
        }
    }

    private static long? CountTensorBytes(params Graph[] graphs)
    {
        try
        {
            using var handles = torch.NewDisposeScope();
            long bytes = 0;
            foreach (var graph in graphs)
            {
                foreach (var t in graph.parameters()) bytes += t.numel() * t.element_size();
                foreach (var t in graph.buffers()) bytes += t.numel() * t.element_size();
            }
            return bytes;
        }
        catch (Exception e) when (e is InvalidOperationException or NotSupportedException or System.Runtime.InteropServices.ExternalException) { return null; }
    }

    internal float[] Synthesize(SileroV56Text.Segment segment, string speaker, int sampleRate, CancellationToken ct)
    {
        if (!_speakers.TryGetValue(speaker, out var id)) throw new ArgumentException("Неизвестный русский голос Silero 5.6.", nameof(speaker));
        if (sampleRate is not (8000 or 24000 or 48000)) throw new ArgumentOutOfRangeException(nameof(sampleRate), "Silero 5.6: выберите 8, 24 или 48 кГц.");
        ct.ThrowIfCancellationRequested();
        using var noGrad = torch.no_grad();
        using var tensors = torch.NewDisposeScope();
        var input = SileroV56Text.Encode(segment, _frontend.Apply(segment.Plain).ToLowerInvariant());
        ct.ThrowIfCancellationRequested();
        var sequence = Row(input.Tokens);
        var (audio, _) = _acoustic.invoke<(Tensor, Tensor)>("buddy_synth", sequence, torch.tensor(new long[] { id }),
            (long)sampleRate, torch.full_like(sequence, (long)input.Type), torch.full_like(sequence, (long)input.BaseType), Row(input.Focus), input.Emphasis, true, 1.0);
        ct.ThrowIfCancellationRequested();
        if (audio.numel() <= 0 || audio.numel() > (long)sampleRate * 120) throw new InvalidDataException("Модель вернула некорректную длину звука.");
        var data = audio.contiguous().data<float>().ToArray();
        if (Array.Exists(data, x => !float.IsFinite(x))) throw new InvalidDataException("Модель вернула некорректные отсчёты звука.");
        return data;
    }

    private static Tensor Row(long[] ids) => torch.tensor(ids).reshape(1, ids.Length);
    public void Dispose() { _acoustic?.Dispose(); _homograph?.Dispose(); _accent?.Dispose(); }
}
