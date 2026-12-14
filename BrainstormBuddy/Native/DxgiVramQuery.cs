using System.Runtime.InteropServices;

namespace BrainstormBuddy.Native;

/// <summary>
/// Лёгкий замер видеопамяти ТЕКУЩЕГО процесса через DXGI 1.4:
/// IDXGIFactory4 → IDXGIAdapter3.QueryVideoMemoryInfo — без WMI-запросов
/// и счётчиков производительности на каждый тик. Фабрика и COM-объекты
/// адаптеров кэшируются на весь процесс: перечисление выполняется один раз,
/// дальше остаются только QueryVideoMemoryInfo по готовым указателям.
///
/// Total считается как local + non-local сегментные группы: они не
/// пересекаются (аллокация живёт ровно в одной группе), поэтому сумма
/// корректна и не дублирует. У встройки (Intel UHD и т.п.) LOCAL обычно
/// пуст — вся память лежит в NON_LOCAL (shared); у дискретки со spill'ом
/// значимы обе. Полный сбой COM (нет DXGI 1.4, проблемы драйвера)
/// возвращает null — вызывающий показывает имя адаптера без мегабайт.
/// </summary>
internal static class DxgiVramQuery
{
    /// <summary>Снимок памяти одного GPU-адаптера, все величины в МБ.
    /// Used — local+non-local потребление ПРОЦЕССА на адаптере;
    /// Budget — суммарный потолок обеих групп; Local/NonLocal — раскладка
    /// total по группам; Dedicated/Shared — конфигурация адаптера
    /// из GetDesc1.</summary>
    internal readonly record struct VramSample(
        long UsedMb, long BudgetMb, long LocalUsedMb, long NonLocalUsedMb,
        long DedicatedMb, long SharedMb);

    private sealed class AdapterSlot
    {
        internal required IDXGIAdapter3 Com { get; init; }
        internal required long DedicatedMb { get; init; }
        internal required long SharedMb { get; init; }
    }

    private static readonly object Sync = new();
    private static object? _factory;                        // IDXGIFactory4 — удерживает перечисление живым
    private static Dictionary<ulong, AdapterSlot>? _byLuid; // null = ещё не перечисляли; пусто = DXGI недоступен

    /// <summary>Потребление VRAM этим процессом на адаптере с данным LUID
    /// (упакованное поле DxgiGpu.Luid). null — DXGI 1.4 недоступна, адаптера
    /// нет в перечислении или оба запроса упали.</summary>
    internal static VramSample? Query(ulong luid)
    {
        lock (Sync)
        {
            try
            {
                var map = _byLuid ??= EnumerateAdapters();
                // «Вечный ноль» не кэшируем: пустая карта чаще всего — транзиентный
                // сбой на старте (драйвер/ранний тик), следующий вызов перечислит
                // заново. Пусто по-настоящему — только без адаптеров вообще.
                if (map.Count == 0) _byLuid = map = EnumerateAdapters();
                if (!map.TryGetValue(luid, out var slot)) return null;
                // Оба сегмента всегда: total = local + non-local, иначе iGPU
                // (память в NON_LOCAL) показывал бы ноль, а dGPU со spill'ом —
                // заниженную цифру. Падение одного запроса гасит только его группу.
                var hasLocal = TryQuery(slot.Com, DXGI_MEMORY_SEGMENT_GROUP_LOCAL, out var local);
                var hasNonLocal = TryQuery(slot.Com, DXGI_MEMORY_SEGMENT_GROUP_NON_LOCAL, out var nonLocal);
                if (!hasLocal && !hasNonLocal) return null;
                var localUsed = hasLocal ? local.CurrentUsage : 0;
                var nonLocalUsed = hasNonLocal ? nonLocal.CurrentUsage : 0;
                var budget = (hasLocal ? local.Budget : 0) + (hasNonLocal ? nonLocal.Budget : 0);
                return new VramSample(ToMb(localUsed + nonLocalUsed), ToMb(budget),
                    ToMb(localUsed), ToMb(nonLocalUsed), slot.DedicatedMb, slot.SharedMb);
            }
            catch
            {
                // COM-облом (гонка с драйвером, потерянный адаптер) — без МБ.
                return null;
            }
        }
    }

    private static Dictionary<ulong, AdapterSlot> EnumerateAdapters()
    {
        var map = new Dictionary<ulong, AdapterSlot>();
        try
        {
            if (CreateFactory() is not IDXGIFactory4 factory) return map;
            _factory = factory;
            for (uint i = 0; ; i++)
            {
                var hr = factory.EnumAdapters1(i, out var adapterObj);
                if (hr == DXGI_ERROR_NOT_FOUND) break;
                if (hr < 0 || adapterObj == null) break;
                // QI на IDXGIAdapter3 — маркер DXGI 1.4: без него QueryVideoMemoryInfo
                // не существует, такой адаптер в карту не берём и RCW отпускаем.
                if (adapterObj is IDXGIAdapter3 adapter && adapter.GetDesc1(out var desc) >= 0)
                {
                    var luid = ((ulong)(uint)desc.AdapterLuid.HighPart << 32) | desc.AdapterLuid.LowPart;
                    map[luid] = new AdapterSlot
                    {
                        Com = adapter,
                        DedicatedMb = ToMb(desc.DedicatedVideoMemory.ToUInt64()),
                        SharedMb = ToMb(desc.SharedSystemMemory.ToUInt64()),
                    };
                }
                else
                {
                    Marshal.ReleaseComObject(adapterObj);
                }
            }
        }
        catch
        {
            // dxgi.dll отсутствует/обломался — пустая карта, фолбэк на имена.
        }
        return map;
    }

    private static object? CreateFactory()
    {
        var iid = typeof(IDXGIFactory4).GUID;
        // CreateDXGIFactory2 — штатная точка входа для IDXGIFactory4 (Windows 8.1+).
        if (CreateDXGIFactory2(0, in iid, out var factory) >= 0 && factory != null) return factory;
        // Фолбэк для старых систем: та же IID через CreateDXGIFactory1.
        return CreateDXGIFactory1(in iid, out var fallback) >= 0 ? fallback : null;
    }

    private static bool TryQuery(IDXGIAdapter3 adapter, int segmentGroup, out DXGI_QUERY_VIDEO_MEMORY_INFO info)
        => adapter.QueryVideoMemoryInfo(0, segmentGroup, out info) >= 0;

    private static long ToMb(ulong bytes) => (long)((bytes + 524288u) / 1048576u);

    private const int DXGI_ERROR_NOT_FOUND = unchecked((int)0x887A0002);
    private const int DXGI_MEMORY_SEGMENT_GROUP_LOCAL = 0;
    private const int DXGI_MEMORY_SEGMENT_GROUP_NON_LOCAL = 1;

    [DllImport("dxgi.dll")]
    private static extern int CreateDXGIFactory1(in Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out object? factory);

    [DllImport("dxgi.dll")]
    private static extern int CreateDXGIFactory2(uint flags, in Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out object? factory);

    // Частичные vtable-объявления: _Gap-заглушки держат порядок слотов,
    // объявлены только реально вызываемые методы (паттерн TtsGpuDeviceResolver).

    [ComImport]
    [Guid("1bc6ea02-ef36-464f-bf0c-21ca39e5168a")] // IDXGIFactory4
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIFactory4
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
    [Guid("645967a4-1392-4310-a798-8053ce3e93fd")] // IDXGIAdapter3 (dxgi1_4.h)
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDXGIAdapter3
    {
        void _Gap1();
        void _Gap2();
        void _Gap3();
        void _Gap4();
        // IDXGIAdapter: EnumOutputs, GetDesc, CheckInterfaceSupport
        void _Gap5();
        void _Gap6();
        void _Gap7();
        // IDXGIAdapter1: GetDesc1 — нужен для dedicated/shared конфигурации.
        [PreserveSig]
        int GetDesc1(out DXGI_ADAPTER_DESC1 desc);
        // IDXGIAdapter2: GetDesc2
        void _Gap9();
        // IDXGIAdapter3: RegisterHardwareContentProtectionTeardownStatusEvent,
        // UnregisterHardwareContentProtectionTeardownStatus
        void _Gap10();
        void _Gap11();
        // IDXGIAdapter3: QueryVideoMemoryInfo — узел 0 (стандартная одноузлевая раскладка).
        [PreserveSig]
        int QueryVideoMemoryInfo(uint nodeIndex, int memorySegmentGroup, out DXGI_QUERY_VIDEO_MEMORY_INFO info);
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
    private struct DXGI_QUERY_VIDEO_MEMORY_INFO
    {
        public ulong Budget;
        public ulong CurrentUsage;
        public ulong AvailableForReservation;
        public ulong CurrentReservation;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Luid
    {
        public uint LowPart;
        public int HighPart;
    }
}
