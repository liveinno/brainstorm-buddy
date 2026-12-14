using System.Buffers.Binary;
using System.IO.Compression;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace BrainstormBuddy.Voice.Tts;

internal static partial class SileroV56Assets
{
    private const int WrapperSize = 5_961_621;
    private static readonly JsonWriterOptions ModelJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    // Fixed acoustic literals from the verified v5_6_ru package. The index in Symbols is
    // the actual symbol ID, and the index in SpeakerNames is the actual speaker ID.
    private const string Symbols = "_~|!+,-.:;?абвгдежзийклмнопрстуфхцчшщъыьэюяё–… ";
    private static readonly string[] SpeakerNames = ["aidar", "baya", "kseniya", "eugene", "xenia"];

    private static void WriteMetadata(ZipArchive package, string directory, CancellationToken ct)
    {
        var wrapper = RequireEntry(package, PackageRoot + "tts_models/model");
        if (wrapper.Length != WrapperSize)
            throw UnexpectedLayout();
        var bytes = new byte[WrapperSize];
        using (var input = wrapper.Open())
        {
            for (var offset = 0; offset < bytes.Length; offset += BufferSize)
            {
                ct.ThrowIfCancellationRequested();
                input.ReadExactly(bytes.AsSpan(offset, Math.Min(BufferSize, bytes.Length - offset)));
            }
        }
        WriteFrontend(bytes, directory, ct);
        ct.ThrowIfCancellationRequested();
        WriteAcousticMetadata(directory);
    }

    // Recipe offsets are decoded-entry offsets in the digest-pinned wrapper (protocol 3).
    // They point to the first MARK and one byte after the last SETITEMS of each selected
    // literal dictionary. The reader is not a pickle VM: no stack, class, global, or reducer
    // lookup, and no package import. Fixed, known tags only delimit literal values.
    private static void WriteFrontend(ReadOnlySpan<byte> bytes, string directory, CancellationToken ct)
    {
        using var file = CreateArtifact(directory, FrontendFile);
        using (var json = new Utf8JsonWriter(file, ModelJson))
        {
            json.WriteStartObject();
            json.WriteStartObject("homo");
            WriteTable(json, "homodict", bytes[3_657_676..3_834_970], Table.Homographs, 2_208, ct);
            WriteTable(json, "compiled_phrases", bytes[3_837_020..5_958_129], Table.Phrases, 1_477, ct);
            json.WriteNumber("window_size", IntAt(bytes, 5_958_694));
            json.WriteEndObject();

            json.WriteStartObject("accent");
            WriteTable(json, "exceptions", bytes[369..826_039], Table.Exceptions, 19_660, ct);
            json.WriteEndObject();

            json.WriteStartObject("tok");
            WriteTable(json, "vocab", bytes[826_864..2_950_000], Table.Vocab, 83_830, ct);
            json.WritePropertyName("never_split");
            WriteMetadataTag(json, "builtins", "set", "builtins.set");
            var markers = new LiteralReader(bytes[826_493..826_526]);
            json.WriteStartArray();
            while (markers.HasData)
                json.WriteStringValue(markers.ReadText());
            json.WriteEndArray();
            json.WriteEndArray();
            json.WriteEndObject();
            json.WriteBoolean("tokenize_chinese_chars", bytes[826_571] switch { 0x88 => true, 0x89 => false, _ => throw UnexpectedLayout() });
            json.WriteNumber("unk_token_id", IntAt(bytes, 3_657_197));
            json.WriteNumber("cls_token_id", IntAt(bytes, 3_657_269));
            json.WriteNumber("sep_token_id", IntAt(bytes, 3_657_221));
            json.WriteNumber("pad_token_id", IntAt(bytes, 3_657_245));
            json.WriteNumber("homo_start_id", IntAt(bytes, 3_657_319));
            json.WriteNumber("homo_end_id", IntAt(bytes, 3_657_345));
            json.WriteStartObject("wordpiece_tokenizer");
            json.WriteStartObject("state");
            json.WriteNumber("max_input_chars_per_word", IntAt(bytes, 3_657_646));
            json.WriteEndObject();
            json.WriteEndObject();
            json.WriteEndObject();
            json.WriteEndObject();
        }
        file.Flush(flushToDisk: true);
    }

    private static void WriteTable(Utf8JsonWriter json, string name, ReadOnlySpan<byte> bytes, Table table, int expectedCount, CancellationToken ct)
    {
        var reader = new LiteralReader(bytes);
        var count = 0;
        json.WriteStartObject(name);
        while (reader.HasData)
        {
            ct.ThrowIfCancellationRequested();
            reader.Expect((byte)'('); // MARK
            while (!reader.TryTake((byte)'u')) // SETITEMS ends one batch
            {
                if (table == Table.Vocab && reader.TryTake((byte)'j'))
                {
                    // The only borrowed key in any selected dictionary. Memo 39344 is the
                    // literal '+' (the accent token); this is not a general memo lookup.
                    reader.ExpectInt32(39_344);
                    json.WritePropertyName("+"u8);
                }
                else
                {
                    json.WritePropertyName(reader.ReadText());
                }

                switch (table)
                {
                    case Table.Homographs:
                        reader.Expect((byte)']'); // list header
                        reader.SkipMemoTag();
                        reader.Expect((byte)'(');
                        json.WriteStartArray();
                        json.WriteStringValue(reader.ReadText());
                        json.WriteStringValue(reader.ReadText());
                        json.WriteEndArray();
                        reader.Expect((byte)'e'); // APPENDS
                        break;
                    case Table.Phrases:
                        WritePhrase(json, ref reader);
                        break;
                    case Table.Exceptions:
                        json.WriteStartArray();
                        json.WriteNumberValue(reader.ReadInt());
                        json.WriteNumberValue(reader.ReadInt());
                        json.WriteEndArray();
                        reader.Expect(0x86); // pair delimiter (TUPLE2)
                        reader.SkipMemoTag();
                        break;
                    case Table.Vocab:
                        json.WriteNumberValue(reader.ReadInt());
                        break;
                }
                count++;
                if (json.BytesPending >= BufferSize)
                {
                    ct.ThrowIfCancellationRequested();
                    json.Flush();
                }
            }
        }
        if (count != expectedCount)
            throw UnexpectedLayout();
        json.WriteEndObject();
    }

    private static void WritePhrase(Utf8JsonWriter json, ref LiteralReader reader)
    {
        reader.Expect((byte)'j');
        reader.ExpectInt32(132_072); // fixed marker for the pattern representation
        var regex = reader.ReadText();
        var flags = reader.ReadInt();
        if (flags != 34)
            throw UnexpectedLayout();
        reader.Expect(0x86);
        reader.SkipMemoTag();
        reader.Expect((byte)'R'); // skip the known tag; never apply a reducer
        reader.SkipMemoTag();

        WriteMetadataTag(json, "re", "_compile", "re._compile");
        json.WriteStringValue(regex);
        json.WriteNumberValue(flags);
        json.WriteEndArray();
        json.WriteEndObject();
    }

    // Preserve the proof's JSON schema. These names are literal labels, not callable handles.
    private static void WriteMetadataTag(Utf8JsonWriter json, string module, string symbol, string name)
    {
        json.WriteStartObject();
        json.WriteString("kind", "reduce");
        json.WriteStartObject("global");
        json.WriteString("kind", "global");
        json.WriteString("module", module);
        json.WriteString("symbol", symbol);
        json.WriteString("name", name);
        json.WriteEndObject();
        json.WriteStartArray("args");
    }

    private static void WriteAcousticMetadata(string directory)
    {
        using var file = CreateArtifact(directory, AcousticMetadataFile);
        using (var json = new Utf8JsonWriter(file, ModelJson))
        {
            json.WriteStartObject();
            json.WriteStartArray("speaker_to_ids");
            json.WriteStartObject();
            for (var i = 0; i < SpeakerNames.Length; i++)
                json.WriteNumber(SpeakerNames[i], i);
            json.WriteEndObject();
            json.WriteEndArray();
            json.WriteStartObject("speaker_to_model");
            foreach (var speaker in SpeakerNames)
                json.WriteNumber(speaker, 0);
            json.WriteEndObject();
            json.WriteStartArray("speakers");
            foreach (var speaker in SpeakerNames)
                json.WriteStringValue(speaker);
            json.WriteEndArray();
            json.WriteString("symbols", Symbols);
            json.WriteStartObject("symbol_to_id");
            for (var i = 0; i < Symbols.Length; i++)
                json.WriteNumber(Symbols.AsSpan(i, 1), i);
            json.WriteEndObject();
            json.WriteString("sos_token", "|");
            json.WriteString("eos_token", "~");
            json.WriteStartArray("alphabet");
            for (var i = 11; i <= 43; i++) // Cyrillic symbols (including ё)
                json.WriteStringValue(Symbols.AsSpan(i, 1));
            json.WriteStringValue("+");
            json.WriteEndArray();
            json.WriteNull("ext_alph");
            json.WriteBoolean("emph_pitch", true);
            json.WriteBoolean("phons", false);
            json.WriteString("phon_sep", " ");
            json.WriteEndObject();
        }
        file.Flush(flushToDisk: true);
    }

    private static int IntAt(ReadOnlySpan<byte> bytes, int offset)
    {
        var reader = new LiteralReader(bytes[offset..]);
        return reader.ReadInt();
    }

    private static InvalidDataException UnexpectedLayout() => new("Unexpected Silero v5.6 literal table layout.");

    private enum Table { Homographs, Phrases, Exceptions, Vocab }

    private ref struct LiteralReader(ReadOnlySpan<byte> bytes)
    {
        private ReadOnlySpan<byte> _remaining = bytes;
        public readonly bool HasData => !_remaining.IsEmpty;

        public ReadOnlySpan<byte> ReadText()
        {
            Expect((byte)'X'); // BINUNICODE, UTF-8 payload
            var text = Take(BinaryPrimitives.ReadInt32LittleEndian(Take(4)));
            SkipMemoTag();
            return text;
        }

        public int ReadInt() => Take(1)[0] switch
        {
            (byte)'K' => Take(1)[0],
            (byte)'M' => BinaryPrimitives.ReadUInt16LittleEndian(Take(2)),
            (byte)'J' => BinaryPrimitives.ReadInt32LittleEndian(Take(4)),
            _ => throw UnexpectedLayout(),
        };

        public bool TryTake(byte tag)
        {
            if (!HasData || _remaining[0] != tag)
                return false;
            _remaining = _remaining[1..];
            return true;
        }

        public void Expect(byte tag)
        {
            if (!TryTake(tag))
                throw UnexpectedLayout();
        }

        public void ExpectInt32(int value)
        {
            if (BinaryPrimitives.ReadInt32LittleEndian(Take(4)) != value)
                throw UnexpectedLayout();
        }

        public void SkipMemoTag()
        {
            if (TryTake((byte)'q'))
                Take(1);
            else
            {
                Expect((byte)'r');
                Take(4);
            }
        }

        private ReadOnlySpan<byte> Take(int count)
        {
            if ((uint)count > (uint)_remaining.Length)
                throw UnexpectedLayout();
            var value = _remaining[..count];
            _remaining = _remaining[count..];
            return value;
        }
    }
}
