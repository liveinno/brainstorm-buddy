using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace BrainstormBuddy.Voice.Tts;

internal static partial class SileroV56Assets
{
    private const string NativeRoot = PackageRoot + ".data/";
    private const string CodeRoot = NativeRoot + "ts_code/";
    private const string NativeCodePrefix = CodeRoot + "code/__torch__/";
    private static readonly DateTimeOffset ZipTimestamp = new(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    // From the persistent storage IDs in ts_code/{0,1,2}/data.pkl of the pinned archive.
    // These ranges are disjoint: no graph receives another graph's weights.
    private static readonly GraphRecipe[] Graphs =
    [
        new(0, AccentorFile, 0, 19, "models/accentor.py", AccentorBridge),
        new(1, HomographFile, 19, 63, "homo_solver/models/model.py", HomographBridge),
        new(2, AcousticFile, 82, 321, "silero_vocoder/jit_model.py", AcousticBridge),
    ];

    private static void WriteNativeGraphs(ZipArchive package, string directory, byte[] buffer, CancellationToken ct)
    {
        // Only the native TorchScript IR at this exact prefix is eligible. The .py suffix is
        // TorchScript's IR format; do not include any Python package module or the wrapper pickle.
        var code = package.Entries.Where(entry => IsNativeCode(entry.FullName))
            .OrderBy(entry => entry.FullName, StringComparer.Ordinal).ToArray();
        if (code.Length != 84)
            throw new InvalidDataException("Unexpected Silero v5.6 native code inventory.");

        foreach (var graph in Graphs)
        {
            ct.ThrowIfCancellationRequested();
            using var file = CreateArtifact(directory, graph.FileName);
            using (var output = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true))
            {
                CopyEntry(RequireEntry(package, NativeRoot + "version"), output, "version", buffer, ct);
                var group = CodeRoot + graph.Group.ToString(CultureInfo.InvariantCulture) + "/";
                CopyEntry(RequireEntry(package, group + "constants.pkl"), output, "constants.pkl", buffer, ct);
                CopyEntry(RequireEntry(package, group + "data.pkl"), output, "data.pkl", buffer, ct);
                for (var i = graph.FirstStorage; i < graph.FirstStorage + graph.StorageCount; i++)
                {
                    var storage = i.ToString(CultureInfo.InvariantCulture) + ".storage";
                    CopyEntry(RequireEntry(package, NativeRoot + storage), output, "data/" + storage, buffer, ct);
                }

                var bridgeTarget = NativeCodePrefix + graph.BridgeTarget;
                if (!code.Any(entry => entry.FullName == bridgeTarget))
                    throw new InvalidDataException($"Missing Silero v5.6 bridge target: {bridgeTarget}.");
                foreach (var entry in code)
                {
                    var target = entry.FullName[CodeRoot.Length..];
                    if (entry.FullName == bridgeTarget)
                        WriteBridgedEntry(entry, output, target, graph.Bridge, ct);
                    else
                        CopyEntry(entry, output, target, buffer, ct);
                }
            }
            file.Flush(flushToDisk: true);
        }
    }

    private static bool IsNativeCode(string name)
    {
        if (!name.StartsWith(NativeCodePrefix, StringComparison.Ordinal) || !name.EndsWith(".py", StringComparison.Ordinal))
            return false;
        var path = name.AsSpan(NativeCodePrefix.Length, name.Length - NativeCodePrefix.Length - 3);
        if (path.IsEmpty) return false;
        foreach (var c in path)
            if (!char.IsAsciiLetterOrDigit(c) && c is not '_' and not '/')
                return false;
        return true;
    }

    private static ZipArchiveEntry RequireEntry(ZipArchive package, string name) => package.GetEntry(name)
        ?? throw new InvalidDataException($"Missing Silero v5.6 ZIP entry: {name}.");

    private static Stream OpenOutputEntry(ZipArchive zip, string name)
    {
        var entry = zip.CreateEntry("archive/" + name, CompressionLevel.NoCompression);
        entry.LastWriteTime = ZipTimestamp;
        entry.ExternalAttributes = 0;
        return entry.Open();
    }

    private static void CopyEntry(ZipArchiveEntry entry, ZipArchive output, string target, byte[] buffer, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var input = entry.Open();
        using var destination = OpenOutputEntry(output, target);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var count = input.Read(buffer);
            if (count == 0) break;
            destination.Write(buffer, 0, count);
        }
    }

    private static void WriteBridgedEntry(ZipArchiveEntry entry, ZipArchive output, string target, string bridge, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var input = new StreamReader(entry.Open(), StrictUtf8, detectEncodingFromByteOrderMarks: false);
        var original = input.ReadToEnd();
        using var writer = new StreamWriter(OpenOutputEntry(output, target), StrictUtf8) { NewLine = "\n" };
        writer.WriteLine(original.TrimEnd());
        writer.WriteLine(bridge.ReplaceLineEndings("\n"));
    }

    private sealed record GraphRecipe(int Group, string FileName, int FirstStorage, int StorageCount, string BridgeTarget, string Bridge);

    // Native TorchScript shims: List[str] input bridge, BERT dequantization, acoustic call bridge.
    // The original model graphs and their stored tensors are otherwise unchanged.
    private const string AccentorBridge = """
          def buddy_logits(self: __torch__.models.accentor.AccentorNgramClean, chars: Tensor, lengths: Tensor) -> Tuple[Tensor, Tensor]:
            abc = ["а", "б", "в", "г", "д", "е", "ё", "ж", "з", "и", "й", "к", "л", "м", "н", "о", "п", "р", "с", "т", "у", "ф", "х", "ц", "ч", "ш", "щ", "ъ", "ы", "ь", "э", "ю", "я"]
            words = annotate(List[str], [])
            offset = 0
            for i in range(torch.size(lengths, 0)):
              letters = annotate(List[str], [])
              for j in range(int(torch.item(torch.select(lengths, 0, i)))):
                c = int(torch.item(torch.select(chars, 0, offset)))
                _a = torch.append(letters, abc[c])
                offset = torch.add(offset, 1)
              _b = torch.append(words, torch.join("", letters))
            return (self).forward(words, )
        """;

    private const string HomographBridge = """
          def buddy_unpack(self: __torch__.homo_solver.models.model.HomoSolverClean) -> int:
            bert = self.bert
            words = bert.embeddings.word_embeddings
            words.weight = torch.mul(bert.scale, torch.sub(torch.clone(words.weight), bert.zero_point))
            return 1
        """;

    private const string AcousticBridge = """
          def buddy_synth(self: __torch__.silero_vocoder.jit_model.MultiTTSModel, sequence: Tensor, speaker: Tensor, sample_rate: int, types: Tensor, base_types: Tensor, focus: Tensor, has_emphasis: bool, emph_pitch: bool, rate: float) -> Tuple[Tensor, Tensor]:
            durs_rate = torch.mul(torch.ones_like(sequence, dtype=6), rate)
            pitch_coefs = torch.ones_like(sequence, dtype=6)
            gt_pitch = annotate(Optional[Tensor], None)
            p = self.pitch_predictor
            typ_count = torch.size(p.pitch_pred.type_embedding.weight, 0)
            if has_emphasis and (not emph_pitch or torch.lt(typ_count, 12)):
              blank = torch.zeros_like(sequence, dtype=11)
              gt_pitch = (p).forward(sequence, speaker, blank, base_types, focus, None, )
            return (self).forward(sequence, speaker, sample_rate, None, durs_rate, pitch_coefs, None, gt_pitch, "cpu", -1, False, types, focus, None, )
        """;
}
