using System.Collections.Generic;
using System.Linq;
using System.Management;

namespace BrainstormBuddy.Native;

/// <summary>
/// Сохранённые пользовательские индексы относятся к WMI. DirectML требует отдельного DXGI-индекса.
/// </summary>
public static class GpuEnumerator
{
    public record GpuInfo(int Index, string Name, long VramMb);

    public static List<GpuInfo> List()
    {
        var res = new List<GpuInfo>();
        try
        {
            using var s = new ManagementObjectSearcher("SELECT Name, AdapterRAM FROM Win32_VideoController");
            int i = 0;
            foreach (ManagementObject o in s.Get())
            {
                string name = o["Name"]?.ToString() ?? $"GPU {i}";
                long vram = 0;
                try { vram = System.Convert.ToInt64(o["AdapterRAM"] ?? 0L) / (1024 * 1024); } catch { }
                res.Add(new GpuInfo(i, name, vram));
                i++;
            }
        }
        catch { }
        return res;
    }

    internal static int? DirectMlIndex(int selection)
    {
        var name = List().FirstOrDefault(g => g.Index == selection)?.Name;
        if (name == null) return null;
        var matches = BrainstormBuddy.Voice.Tts.TtsGpuDeviceResolver.HardwareAdapters()
            .Where(g => string.Equals(g.Name.Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase)).ToArray();
        return matches.Length == 1 ? matches[0].Index : null;
    }

    /// <summary>Индекс дискретной видеокарты (не Intel/встройка), с наибольшим VRAM; иначе -1.</summary>
    public static int BestDiscreteIndex()
    {
        var disc = List()
            .Where(g => !IsIntegrated(g.Name))
            .OrderByDescending(g => g.VramMb)
            .FirstOrDefault();
        return disc?.Index ?? -1;
    }

    private static bool IsIntegrated(string name) =>
        name.Contains("Intel", System.StringComparison.OrdinalIgnoreCase) ||
        name.Contains("UHD", System.StringComparison.OrdinalIgnoreCase) ||
        name.Contains("Iris", System.StringComparison.OrdinalIgnoreCase) ||
        name.Contains("Radeon(TM) Graphics", System.StringComparison.OrdinalIgnoreCase) ||
        name.Contains("Microsoft Basic", System.StringComparison.OrdinalIgnoreCase);
}
