using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using BrainstormBuddy.Services;

namespace BrainstormBuddy.Native;

/// <summary>
/// Ограничитель ресурсов процессов через Windows Job Objects:
/// жёсткий CPU-cap (CpuRate в сотых процентах) и лимит памяти (job/process).
/// Создан для worker-процессов Omni-TTS; на внутрипроцессный режим Job Object
/// НЕ вешается (жёсткий лимит памяти на главный WPF-процесс крашил бы приложение —
/// там действует только thread-cap ORT через VoiceLocalConfig).
/// </summary>
internal static class ProcessResourceLimiter
{
    private const uint JobObjectExtendedLimitInformation = 9;
    private const uint JobObjectCpuRateControlInformation = 15;
    private const uint JOB_OBJECT_CPU_RATE_CONTROL_ENABLE = 0x1;
    private const uint JOB_OBJECT_CPU_RATE_CONTROL_HARD_CAP = 0x4;
    private const uint JOB_OBJECT_LIMIT_JOB_MEMORY = 0x00000200;
    private const uint JOB_OBJECT_LIMIT_PROCESS_MEMORY = 0x00000100;
    /// <summary>
    /// Эффективное число потоков ONNX из VoiceLocalConfig (то же правило, что
    /// OrtSessionHelper.EffectiveThreads в Core): CpuMaxThreads>0 — жёсткий кап;
    /// иначе CpuMaxPercent<100 — доля от числа ядер; иначе 0 (авто).
    /// </summary>
    public static int ComputeEffectiveThreads(int cpuMaxThreads, int cpuMaxPercent)
    {
        var cores = Math.Max(1, Environment.ProcessorCount);
        if (cpuMaxThreads > 0) return Math.Clamp(cpuMaxThreads, 1, cores);
        var pct = Math.Clamp(cpuMaxPercent, 10, 100);
        if (pct >= 100) return 0;
        return Math.Max(1, (int)Math.Floor(cores * pct / 100.0));
    }

    /// <summary>
    /// Создаёт именованный Job Object с hard-cap CPU (percent*100 CpuRate)
    /// и опциональным лимитом RAM, назначает его процессу. Возвращает handle
    /// (клиент обязан освободить Dispose/CloseHandle; процесс выживет после
    /// закрытия — Job Object контролируется пока жив хоть один handle).
    /// null — не-Windows или применение невозможно.
    /// </summary>
    public static SafeHandle? ApplyToProcess(Process process, int cpuMaxPercent, int maxRamMb, LoggingService? log = null)
    {
        if (!OperatingSystem.IsWindows()) return null;
        if (cpuMaxPercent >= 100 && maxRamMb <= 0) return null;
        try
        {
            var job = CreateJobObjectW(IntPtr.Zero, null);
            if (job.IsInvalid) return null;

            if (cpuMaxPercent is > 0 and < 100)
            {
                var cpu = new JOBOBJECT_CPU_RATE_CONTROL_INFORMATION
                {
                    ControlFlags = JOB_OBJECT_CPU_RATE_CONTROL_ENABLE | JOB_OBJECT_CPU_RATE_CONTROL_HARD_CAP,
                    CpuRate = (uint)Math.Clamp(cpuMaxPercent, 1, 99) * 100u, // сотые процента: 90% → 9000
                };
                if (!SetInformationJobObject(job, JobObjectCpuRateControlInformation,
                        ref cpu, Marshal.SizeOf<JOBOBJECT_CPU_RATE_CONTROL_INFORMATION>()))
                {
                    log?.Warn($"Job CPU cap failed: {new Win32Exception(Marshal.GetLastWin32Error()).Message}", "TTS");
                }
            }

            if (maxRamMb > 0)
            {
                var limit = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
                {
                    BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION
                    {
                        LimitFlags = JOB_OBJECT_LIMIT_JOB_MEMORY,
                    },
                    JobMemoryLimit = (UIntPtr)((ulong)maxRamMb * 1024UL * 1024UL),
                };
                if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation,
                        ref limit, Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>()))
                {
                    log?.Warn($"Job memory cap failed: {new Win32Exception(Marshal.GetLastWin32Error()).Message}", "TTS");
                }
            }

            if (!AssignProcessToJobObject(job, process.Handle))
            {
                log?.Warn($"AssignProcessToJobObject failed: {new Win32Exception(Marshal.GetLastWin32Error()).Message}", "TTS");
                job.Dispose();
                return null;
            }
            return job;
        }
        catch (Exception ex)
        {
            log?.Warn($"ProcessResourceLimiter: {ex.Message}", "TTS");
            return null;
        }
    }

    /// <summary>
    /// Мягкая альтернатива Job Object для ВНУТРИПРОЦЕССНОГО режима при
    /// CpuMaxPercent<100: понижает приоритет процесса до BelowNormal —
    /// TTS-вычисления уступают CPU UI/аудио без жёсткого капа (потоки ORT при
    /// этом уже урезаны через SessionOptions). Безопасно и обратимо.
    /// </summary>
    public static void ApplyInProcessCpuPriority(int cpuMaxPercent, LoggingService? log = null)
    {
        if (!OperatingSystem.IsWindows() || cpuMaxPercent >= 100 || cpuMaxPercent <= 0) return;
        try
        {
            using var self = Process.GetCurrentProcess();
            if (self.PriorityClass != ProcessPriorityClass.BelowNormal)
                self.PriorityClass = ProcessPriorityClass.BelowNormal;
        }
        catch (Exception ex) { log?.Debug($"PriorityClass: {ex.Message}", "TTS"); }
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeJobHandle CreateJobObjectW(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(SafeHandle hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(SafeHandle hJob, uint infoClass,
        ref JOBOBJECT_CPU_RATE_CONTROL_INFORMATION info, int length);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(SafeHandle hJob, uint infoClass,
        ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION info, int length);

    private sealed class SafeJobHandle : Microsoft.Win32.SafeHandles.SafeHandleZeroOrMinusOneIsInvalid
    {
        public SafeJobHandle() : base(true) { }
        protected override bool ReleaseHandle() => CloseHandle(handle);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
        public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_CPU_RATE_CONTROL_INFORMATION
    {
        public uint ControlFlags;
        public uint CpuRate;
    }
}
