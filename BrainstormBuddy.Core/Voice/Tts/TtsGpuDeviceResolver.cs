using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace BrainstormBuddy.Voice.Tts;
public sealed record DxgiGpu(int Index, string Name, ulong Luid, long VramMb);

/// <summary>
/// Разрешение «индекса GPU из настроек» в честные device-id ONNX-провайдеров.
///
/// Проблема, которую это закрывает: в системе с iGPU + dGPU один и тот же
/// индекс означает РАЗНЫЕ устройства у разных провайдеров —
///   • DirectML ждёт DXGI-индекс адаптера (EnumAdapters1);
///   • CUDA ждёт ordinal СРЕДИ NVIDIA-устройств (единственная RTX 4050 — CUDA 0).
/// Передача «голого» TtsGpuDeviceIndex в оба провайдера ставила CUDA на
/// несуществующий device 1 (или на Intel UHD под индексом 0): выбор GPU в
/// настройках фактически не работал.
///
/// Источник правды — DXGI-перечисление (dxgi.dll CreateDXGIFactory1 +
/// EnumAdapters1): тот же порядок, который видит DirectML. Пользовательский
/// индекс (GpuEnumerator на вкладке настроек выводит адаптеры в том же
/// аппаратном порядке) трактуется как индекс этого списка. Полный сбой
/// перечисления — честная пустая выборка, движок фолбэчит на device 0.
/// </summary>
public static class TtsGpuDeviceResolver
{
    /// <summary>Physical devices as seen by DirectML and Windows GPU performance counters.</summary>
    public static IReadOnlyList<DxgiGpu> HardwareAdapters() => EnumerateAdapters()
        .Where(a => !a.IsSoftware).Select(a => new DxgiGpu(a.DxgiIndex, a.Name, a.Luid, a.DedicatedVramMb)).ToArray();

    /// <summary>Аппаратный GPU-адаптер в порядке DXGI.</summary>
    internal sealed record Adapter(
        int DxgiIndex,
        string Name,
        uint VendorId,
        long DedicatedVramMb,
        bool IsSoftware)
    {
        internal ulong Luid { get; init; }
        public bool IsNvidia => VendorId == 0x10DE;
        /// <summary>Intel/Microsoft Basic/прочая «встройка» — не дискретка.</summary>
        public bool IsIntegrated =>
            VendorId == 0x8086 || // Intel
            IsSoftware ||
            Name.Contains("Intel", StringComparison.OrdinalIgnoreCase) ||
            Name.Contains("Microsoft Basic", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Итог выбора: какой адаптер взяли, индекс для DirectML (DXGI) и ordinal
    /// для CUDA (-1 — выбранный адаптер не NVIDIA: CUDA-пробу пропускаем и
    /// идём сразу в DirectML на этом адаптере).
    /// </summary>
    internal sealed record Selection(
        Adapter? Adapter,
        int DmlDeviceId,
        int CudaOrdinal,
        bool AutoResolved,
        string Describe);

    /// <summary>Все аппаратные адаптеры (Programmable Display excluded). Пусто при сбое DXGI.</summary>
    internal static List<Adapter> EnumerateAdapters()
    {
        var list = new List<Adapter>();
        if (!OperatingSystem.IsWindows()) return list;
        try
        {
            EnumAdaptersViaDxgi(list);
        }
        catch
        {
            // dxgi недоступен/обломался — без адаптеров движок уйдёт в авто-дефолты.
        }
        return list;
    }

    /// <summary>
    /// Разрешить выбор: <paramref name="configuredIndex"/> ≥ 0 — точный адаптер
    /// (DXGI-индекс из списка настроек; out-of-range → авто с пометкой);
    /// -1 — авто: NVIDIA с максимумом VRAM → любая дискретка → первый адаптер.
    /// </summary>
    internal static Selection Resolve(IReadOnlyList<Adapter> adapters, int configuredIndex)
    {
        Adapter? chosen = null;
        var auto = configuredIndex < 0;
        var note = "";

        if (!auto && adapters.FirstOrDefault(a => !a.IsSoftware && a.DxgiIndex == configuredIndex) is { } exact)
        {
            chosen = exact;
        }
        else
        {
            if (!auto)
            {
                note = $" (запрошенный индекс {configuredIndex} вне списка из {adapters.Count} — авто)";
                auto = true;
            }
            chosen =
                adapters.Where(a => a.IsNvidia && !a.IsSoftware)
                        .OrderByDescending(a => a.DedicatedVramMb).FirstOrDefault()
                ?? adapters.Where(a => !a.IsIntegrated).OrderByDescending(a => a.DedicatedVramMb).FirstOrDefault()
                ?? adapters.FirstOrDefault();
        }

        if (chosen is null)
        {
            // DXGI молчит: честные нулевые дефолты — CUDA 0 / DML 0 (прежнее поведение).
            return new Selection(null, 0, configuredIndex < 0 ? 0 : -1, configuredIndex < 0,
                "адаптеры не перечислены (DXGI недоступен) — device 0");
        }

        var cudaOrdinal = chosen.IsNvidia ? CudaOrdinalOf(adapters, chosen.DxgiIndex) : -1;
        var descr = $"GPU: \"{chosen.Name}\" (DXGI #{chosen.DxgiIndex}, vendor 0x{chosen.VendorId:X4}, " +
            $"VRAM≈{chosen.DedicatedVramMb} МБ) — dmlDeviceId={chosen.DxgiIndex}, " +
            (cudaOrdinal >= 0 ? $"cudaOrdinal={cudaOrdinal}" : "CUDA пропущена (не NVIDIA)") +
            $"{(auto ? " [auto]" : " [выбран вручную]")}{note}";
        return new Selection(chosen, chosen.DxgiIndex, cudaOrdinal, auto, descr);
    }

    /// <summary>Ordinal адаптера среди NVIDIA-устройств (CUDA device_id). Не NVIDIA → -1.</summary>
    internal static int CudaOrdinalOf(IReadOnlyList<Adapter> adapters, int dxgiIndex)
    {
        var ordinal = 0;
        foreach (var a in adapters)
        {
            if (!a.IsNvidia || a.IsSoftware) continue;
            if (a.DxgiIndex == dxgiIndex) return ordinal;
            ordinal++;
        }
        return -1;
    }

    // ───────────────────────── DXGI interop ─────────────────────────

    [SupportedOSPlatform("windows")]
    private static void EnumAdaptersViaDxgi(List<Adapter> list)
    {
        var hr = CreateDXGIFactory1(typeof(IDXGIFactory1).GUID, out var factoryObj);
        if (hr < 0 || factoryObj is not IDXGIFactory1 factory) return;
        try
        {
            for (uint i = 0; ; i++)
            {
                hr = factory.EnumAdapters1(i, out var adapterObj);
                if (hr == DXGI_ERROR_NOT_FOUND) break;
                if (hr < 0 || adapterObj is not IDXGIAdapter1 adapter) break;
                try
                {
                    if (adapter.GetDesc1(out var desc) < 0) continue;
                    var flags = (int)desc.Flags;
                    if ((flags & DXGI_ADAPTER_FLAG_SOFTWARE) != 0)
                    {
                        // Софтверный адаптер (Microsoft Basic Render) в выборку не берём,
                        // но помечаем — он может быть единственным (fallback в Resolve).
                        list.Add(new Adapter(
                            checked((int)i), desc.Description.TrimEnd('\0'), desc.VendorId,
                            (long)(desc.DedicatedVideoMemory.ToUInt64() / (1024 * 1024)),
                            IsSoftware: true));
                        continue;
                    }
                    list.Add(new Adapter(
                        checked((int)i), desc.Description.TrimEnd('\0'), desc.VendorId,
                        (long)(desc.DedicatedVideoMemory.ToUInt64() / (1024 * 1024)),
                        IsSoftware: false) { Luid = ((ulong)(uint)desc.AdapterLuid.HighPart << 32) | desc.AdapterLuid.LowPart });
                }
                finally
                {
                    Marshal.ReleaseComObject(adapter);
                }
            }
        }
        finally
        {
            Marshal.ReleaseComObject(factory);
        }
    }

    private const int DXGI_ERROR_NOT_FOUND = unchecked((int)0x887A0002);
    private const int DXGI_ADAPTER_FLAG_SOFTWARE = 2;

    [DllImport("dxgi.dll")]
    private static extern int CreateDXGIFactory1(in Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out object? factory);

    [ComImport]
    [Guid("770aae78-f26f-4dba-a829-253c83d1b387")] // IDXGIFactory1
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIFactory1
    {
        // IDXGIObject: SetPrivateData, SetPrivateDataInterface, GetPrivateData, GetParent
        void _Gap1();
        void _Gap2();
        void _Gap3();
        void _Gap4();
        // IDXGIFactory: EnumAdapters, MakeWindowAssociation, GetWindowAssociation,
        // CreateSwapChain, CreateSoftwareAdapter
        void _Gap5();
        void _Gap6();
        void _Gap7();
        void _Gap8();
        void _Gap9();
        // IDXGIFactory1: EnumAdapters1
        [PreserveSig]
        int EnumAdapters1(uint adapter, [MarshalAs(UnmanagedType.Interface)] out object? adapter1);
    }

    [ComImport]
    [Guid("29038f61-3839-4626-91fd-086879011a05")] // IDXGIAdapter1
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIAdapter1
    {
        // IDXGIObject: 4 метода
        void _Gap1();
        void _Gap2();
        void _Gap3();
        void _Gap4();
        // IDXGIAdapter: EnumOutputs, GetDesc, CheckInterfaceSupport
        void _Gap5();
        void _Gap6();
        void _Gap7();
        // IDXGIAdapter1: GetDesc1
        [PreserveSig]
        int GetDesc1(out DXGI_ADAPTER_DESC1 desc);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DXGI_ADAPTER_DESC1
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string Description;
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public UIntPtr DedicatedVideoMemory;
        public UIntPtr DedicatedSystemMemory;
        public UIntPtr SharedSystemMemory;
        public Luid AdapterLuid;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Luid
    {
        public uint LowPart;
        public int HighPart;
    }
}
