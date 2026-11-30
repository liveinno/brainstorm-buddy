using System.IO.Compression;
using System.Text;

namespace BrainstormBuddy.Voice.Tts;

/// <summary>
/// Одноразовый перепаковщик PyTorch torch.package `v4_ru.pt` в TorchScript-zip,
/// который понимает TorchSharp (libtorch jit::load читает PyTorchStreamReader-
/// архив с записями archive/data.pkl + archive/data/N, а не иерархию torch.package).
///
/// Отображение записей (проверено пробником .work/voice-stage2/probe/TtsProbe):
///   v4_ru/.data/ts_code/0/data.pkl      → archive/data.pkl
///   v4_ru/.data/ts_code/0/constants.pkl → archive/constants.pkl
///   v4_ru/.data/version                 → archive/version
///   v4_ru/.data/ts_code/code/**         → archive/code/**
///   v4_ru/.data/*.storage               → archive/data/{имя_файла}
///
/// В archive/code/__torch__/silero_vocoder/jit_model.py дописываются методы
/// unpack_c_sharp/synth_c_sharp (см. SileroLocalTtsEngine). Результат пишется рядом
/// с источником как `v4_ru_cs.torchscript.pt` и переиспользуется между запусками.
/// </summary>
internal static class SileroTorchScriptRepacker
{
    private const string Prefix = "v4_ru/.data/";
    private const string TsCodePrefix = "v4_ru/.data/ts_code/code/";
    private const string JitModelEntry = "v4_ru/.data/ts_code/code/__torch__/silero_vocoder/jit_model.py";

    /// <summary>
    /// Возвращает путь к TorchScript-архиву: если `src` уже .torchscript.pt — как есть;
    /// иначе перепаковывает (один раз, кэш на диске).
    /// </summary>
    public static string EnsureTorchScriptArchive(string src, Action<string>? log = null)
    {
        if (src.EndsWith(".torchscript.pt", StringComparison.OrdinalIgnoreCase)
            && File.Exists(src))
            return src;

        var dst = Path.Combine(Path.GetDirectoryName(src)!, "v4_ru_cs.torchscript.pt");
        if (File.Exists(dst))
            return dst; // уже перепаковано ранее

        var tmp = dst + ".tmp";
        try
        {
            Repack(src, tmp);
            if (File.Exists(dst)) File.Delete(dst);
            File.Move(tmp, dst);
            log?.Invoke($"Silero: torch.package перепакован в TorchScript-zip: {dst}");
            return dst;
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }
    }

    /// <summary>
    /// Удаляет кэшированный TorchScript-архив рядом с `src` (битый/нулевой кэш
    /// после убийства процесса посреди Move возвращался бы вечно — jit.load
    /// падал на каждом старте). Вызывается перед повторной перепаковкой.
    /// </summary>
    public static void InvalidateTorchScriptCache(string src)
    {
        var dst = Path.Combine(Path.GetDirectoryName(src)!, "v4_ru_cs.torchscript.pt");
        try { if (File.Exists(dst)) File.Delete(dst); } catch { /* кэш не критичен */ }
    }

    private static void Repack(string src, string dst)
    {
        using var srcFs = File.OpenRead(src);
        using var srcZip = new ZipArchive(srcFs, ZipArchiveMode.Read);
        using var dstFs = File.Create(dst);
        using var dstZip = new ZipArchive(dstFs, ZipArchiveMode.Create);

        var patched = false;
        foreach (var entry in srcZip.Entries)
        {
            var target = MapEntryName(entry.FullName);
            if (target is null) continue;

            var outEntry = dstZip.CreateEntry(target, CompressionLevel.NoCompression);
            using var inS = entry.Open();
            using var outS = outEntry.Open();

            if (entry.FullName == JitModelEntry)
            {
                using var sr = new StreamReader(inS, Encoding.UTF8);
                var py = PatchJitModel(sr.ReadToEnd());
                patched = true;
                var bytes = Encoding.UTF8.GetBytes(py);
                outS.Write(bytes, 0, bytes.Length);
            }
            else
            {
                inS.CopyTo(outS);
            }
        }

        if (!patched)
            throw new InvalidDataException(
                $"Silero: в архиве не найден {JitModelEntry} — неизвестный layout torch.package");
    }

    private static string? MapEntryName(string name)
    {
        return name switch
        {
            "v4_ru/.data/ts_code/0/data.pkl" => "archive/data.pkl",
            "v4_ru/.data/ts_code/0/constants.pkl" => "archive/constants.pkl",
            "v4_ru/.data/version" => "archive/version",
            _ when name.StartsWith(TsCodePrefix, StringComparison.Ordinal)
                => "archive/code/" + name[TsCodePrefix.Length..],
            _ when name.StartsWith(Prefix, StringComparison.Ordinal)
                   && name.EndsWith(".storage", StringComparison.Ordinal)
                => "archive/data/" + Path.GetFileName(name),
            _ => null,
        };
    }

    /// <summary>
    /// Вставляет unpack_c_sharp/synth_c_sharp перед `_tokenize_clean` в jit_model.py.
    /// </summary>
    private static string PatchJitModel(string py)
    {
        const string needle = "  def _tokenize_clean(";
        const string helper =
            "  def unpack_c_sharp(self: __torch__.silero_vocoder.jit_model.AccentorTTSSystem) -> int:\n" +
            "    _acc = self.accentor\n" +
            "    _emb = _acc.embedding\n" +
            "    _emb.weight = torch.mul(_acc.scale, torch.sub(torch.to(_emb.weight, 6), _acc.zero_point))\n" +
            "    return 1\n" +
            "  def synth_c_sharp(self: __torch__.silero_vocoder.jit_model.AccentorTTSSystem,\n" +
            "    sent_idx: Tensor,\n" +
            "    clean_idx: Tensor,\n" +
            "    speaker_ids: Tensor,\n" +
            "    sr: int=48000,\n" +
            "    put_yo: bool=True,\n" +
            "    put_accent: bool=True) -> Tensor:\n" +
            "    _tbl = torch.list(\" !+,-.:;?0123456789=#abcdefghijklmnopqrstuvwxyz\")\n" +
            "    _sc = annotate(List[str], [])\n" +
            "    for _i in range(torch.size(sent_idx, 0)):\n" +
            "      _0 = torch.append(_sc, _tbl[int(torch.item(torch.select(sent_idx, 0, _i)))])\n" +
            "    _cc = annotate(List[str], [])\n" +
            "    for _j in range(torch.size(clean_idx, 0)):\n" +
            "      _1 = torch.append(_cc, _tbl[int(torch.item(torch.select(clean_idx, 0, _j)))])\n" +
            "    _sentence = torch.join(\"\", _sc)\n" +
            "    _clean = torch.join(\"\", _cc)\n" +
            "    _cs_b = annotate(List[Optional[int]], [None])\n" +
            "    _cs_res = (self).forward([_sentence], [_clean], _cs_b, [1.0], [1.0], speaker_ids, sr, \"cpu\", put_yo, put_accent, None, None, )\n" +
            "    _cs_audio, _cs_meta = _cs_res\n" +
            "    return _cs_audio\n";
        var idx = py.IndexOf(needle, StringComparison.Ordinal);
        return idx < 0
            ? throw new InvalidDataException("Silero: якорь `_tokenize_clean` не найден в jit_model.py")
            : py.Insert(idx, helper);
    }
}
