using System.IO.MemoryMappedFiles;
using System.Text;

namespace BrainstormBuddy.Voice.Tts;

/// <summary>
/// NPY-файл (float32, C-order) через memory mapping: файл не читается в
/// managed-кучу целиком — каждая <see cref="ReadRow"/> тянет из страничного
/// кеша ОС только нужные <c>Columns * sizeof(float)</c> байт.
///
/// Появился из-за text_embedding.npy (1 187 МБ, ~155k×2048): полный float[]
/// держал в RAM ~1,2 ГБ и копировался при каждом .Clone(). Эмбеддинговая
/// таблица нужна только точечно (по token_id берётся одна строка), поэтому
/// вся таблица живёт в страничном кеше, а в куче оседают только реально
/// запрошенные строки.
/// </summary>
internal sealed class MemoryMappedNpyReader : IDisposable
{
    private FileStream? _fs;
    private MemoryMappedFile? _mmf;
    private MemoryMappedViewAccessor? _view;
    private long _dataOffset;
    private readonly object _ioLock = new();

    /// <summary>Число строк (dim0) или общий элементный объём для 1-D файлов.</summary>
    public long Rows { get; private set; }

    /// <summary>Число столбцов (dim1); 1-D файл трактуется как Rows×1.</summary>
    public long Columns { get; private set; }

    /// <summary>Смещение данных от начала файла (после заголовка).</summary>
    public long DataOffset => _dataOffset;

    /// <summary>Байт на элемент (float32 = 4). Не 4 → файл не float32, читать нельзя.</summary>
    public int ElementSize { get; private set; } = 4;

    private MemoryMappedNpyReader() { }

    /// <summary>
    /// Открывает .npy, парсит заголовок, мапит данные. Бросает
    /// InvalidDataException на битом формате / не-float32 dtype.
    /// </summary>
    public static MemoryMappedNpyReader Open(string path)
    {
        var r = new MemoryMappedNpyReader();
        try
        {
            // Один FileStream на жизнь reader'а: mmap оставляем его открытым,
            // чтобы он не закрылся из-под view (leaveOpen: true → fs живём наш).
            var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            try
            {
                var header = ParseHeader(fs);
                r.Rows = header.rows;
                r.Columns = header.cols;
                r._dataOffset = header.dataOffset;
                r.ElementSize = 4;
                var mapLength = Math.Max(0, fs.Length - r._dataOffset);
                r._mmf = MemoryMappedFile.CreateFromFile(
                    fs, mapName: null, capacity: 0,
                    MemoryMappedFileAccess.Read, HandleInheritability.None,
                    leaveOpen: true);
                r._fs = fs;
                r._view = r._mmf.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
                if (mapLength < r.Rows * r.Columns * r.ElementSize)
                    throw new InvalidDataException(
                        $"NPY: данные короче заявленного shape ({r.Rows}×{r.Columns}) — файл {path}");
                return r;
            }
            catch
            {
                fs.Dispose();
                throw;
            }
        }
        catch
        {
            r.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Считывает строку <paramref name="rowIndex"/> в <paramref name="destination"/>
    /// (длина ≥ Columns). Только Columns*4 байт проходят в managed-память;
    /// вызывающий может переиспользовать буфер — выделений нет.
    /// </summary>
    public void ReadRow(long rowIndex, float[] destination)
    {
        var view = _view ?? throw new ObjectDisposedException(nameof(MemoryMappedNpyReader));
        if (rowIndex < 0 || rowIndex >= Rows)
            throw new ArgumentOutOfRangeException(nameof(rowIndex), rowIndex,
                $"строк вне диапазона 0..{Rows - 1}");
        if (destination.LongLength < Columns)
            throw new ArgumentException(
                $"destination слишком короткий: {destination.Length} < {Columns}", nameof(destination));
        var offset = _dataOffset + rowIndex * Columns * ElementSize;
        lock (_ioLock)
        {
            view.ReadArray(offset, destination, 0, checked((int)Columns));
        }
    }

    /// <summary>Считывает всю таблицу построчно в плоский массив (для матриц проекций — вызывается один раз на загрузку).</summary>
    public float[] ReadAllFlat()
    {
        var total = checked((int)(Rows * Columns));
        var result = new float[total];
        var row = new float[Columns];
        for (long r = 0; r < Rows; r++)
        {
            ReadRow(r, row);
            row.CopyTo(result, checked((int)(r * Columns)));
        }
        return result;
    }

    /// <summary>Считывает всю таблицу в float[,] (совместимость с EmbeddingStore CpProjection).</summary>
    public float[,] ReadAllFloat2D()
    {
        var result = new float[Rows, Columns];
        var row = new float[Columns];
        for (long r = 0; r < Rows; r++)
        {
            ReadRow(r, row);
            for (int c = 0; c < row.Length; c++)
                result[r, c] = row[c];
        }
        return result;
    }

    public void Dispose()
    {
        _view?.Dispose();
        _view = null;
        _mmf?.Dispose();
        _mmf = null;
        _fs?.Dispose();
        _fs = null;
    }

    // ───────────────────────── заголовок ─────────────────────────

    private static (long rows, long cols, long dataOffset) ParseHeader(FileStream fs)
    {
        // NPY v1.0: \x93NUMPY | major | minor | headerLen(u16le) | header(py-dict, ASCII)
        // v2.0/3.0: headerLen — u32le. Читаем минимум: '\x93NUMPY' + 2 байта версии.
        Span<byte> magic = stackalloc byte[8];
        if (fs.Read(magic) < 8 || magic[0] != 0x93 ||
            magic[1] != 'N' || magic[2] != 'U' || magic[3] != 'M' ||
            magic[4] != 'P' || magic[5] != 'Y')
            throw new InvalidDataException("NPY: неверная сигнатура (ожидался \\x93NUMPY)");

        int major = magic[6];
        int minor = magic[7];
        long headerLen;
        if (major == 1)
        {
            Span<byte> len = stackalloc byte[2];
            if (fs.Read(len) < 2) throw new InvalidDataException("NPY: усечённый headerLen");
            headerLen = len[0] | (len[1] << 8);
        }
        else
        {
            Span<byte> len = stackalloc byte[4];
            if (fs.Read(len) < 4) throw new InvalidDataException("NPY: усечённый headerLen");
            headerLen = len[0] | (len[1] << 8) | (len[2] << 16) | (len[3] << 24);
        }
        if (headerLen <= 0 || headerLen > 1 << 20)
            throw new InvalidDataException($"NPY: подозрительная длина заголовка {headerLen}");

        var headerBytes = new byte[headerLen];
        var read = fs.Read(headerBytes, 0, headerBytes.Length);
        if (read < headerBytes.Length)
            throw new InvalidDataException("NPY: усечённый заголовок");
        var header = Encoding.ASCII.GetString(headerBytes).TrimEnd('\0', ' ', '\n');

        // dtype: '<f4' (float32 LE). '<f8'/'<i8' и т.п. — не наш формат.
        var descr = ExtractString(header, "'descr'");
        if (descr is not ("<f4" or "|f4" or "=f4"))
            throw new InvalidDataException($"NPY: dtype '{descr}' не float32 — mmap читает только <f4");
        if (ExtractBool(header, "'fortran_order'"))
            throw new InvalidDataException("NPY: fortran_order=True не поддержан (нужен C-order)");
        var shape = ExtractShape(header);
        if (shape.Length is < 1 or > 2)
            throw new InvalidDataException($"NPY: поддержаны только 1-D/2-D массивы, shape=({string.Join(',', shape)})");

        var rows = shape[0];
        var cols = shape.Length == 2 ? shape[1] : 1;
        var dataOffset = fs.Position; // заголовок только что дочитан — данные начинаются здесь
        return (rows, cols, dataOffset);
    }

    private static string? ExtractString(string header, string key)
    {
        var i = header.IndexOf(key, StringComparison.Ordinal);
        if (i < 0) return null;
        i += key.Length;
        while (i < header.Length && header[i] != ':') i++;
        if (i >= header.Length) return null;
        i++;
        var start = header.IndexOf('\'', i);
        if (start < 0) return null;
        var end = header.IndexOf('\'', start + 1);
        return end < 0 ? null : header[(start + 1)..end];
    }

    private static bool ExtractBool(string header, string key)
    {
        var i = header.IndexOf(key, StringComparison.Ordinal);
        return i >= 0 && header.IndexOf("True", i, StringComparison.Ordinal) is var t &&
               t >= 0 && t < i + key.Length + 12;
    }

    private static long[] ExtractShape(string header)
    {
        var i = header.IndexOf("'shape'", StringComparison.Ordinal);
        if (i < 0) throw new InvalidDataException("NPY: в заголовке нет 'shape'");
        var open = header.IndexOf('(', i);
        var close = header.IndexOf(')', open);
        if (open < 0 || close < 0) throw new InvalidDataException("NPY: битый tuple shape");
        var inside = header[(open + 1)..close];
        var parts = inside.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var dims = new long[parts.Length];
        for (var k = 0; k < parts.Length; k++)
        {
            if (!long.TryParse(parts[k], out dims[k]) || dims[k] < 0)
                throw new InvalidDataException($"NPY: нечисловой размер '{parts[k]}'");
        }
        return dims;
    }
}
