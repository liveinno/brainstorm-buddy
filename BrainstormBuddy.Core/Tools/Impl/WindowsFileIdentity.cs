using System.Buffers;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using Microsoft.Win32.SafeHandles;

namespace BrainstormBuddy.Tools.Impl;

// Metadata-only checks: a DOS spelling is not proof of a file's location or its only name.
internal static class WindowsFileIdentity
{
    private const uint BackupSemantics = 0x02000000; // permits opening a directory
    private const uint OpenReparsePoint = 0x00200000;
    private const string DosPrefix = @"\\?\";

    internal static bool MatchesOrdinaryPath(string path)
    {
        using var handle = Open(path, OpenReparsePoint);
        if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info) ||
            (info.Attributes & FileAttributes.ReparsePoint) != 0 ||
            ((info.Attributes & FileAttributes.Directory) == 0 && info.NumberOfLinks != 1)) return false;

        var buffer = ArrayPool<char>.Shared.Rent(Math.Max(512, DosPrefix.Length + path.Length + 1));
        try
        {
            // SUBST names use an indirect DOS mapping, not a volume device.
            ReadOnlySpan<char> device = buffer;
            if (QueryDosDeviceW(path[..2], buffer, (uint)buffer.Length) == 0 ||
                !device.StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase)) return false;

            var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0);
            if (length == 0 || length >= buffer.Length) return false;
            ReadOnlySpan<char> final = buffer.AsSpan(0, (int)length);
            return final.StartsWith(DosPrefix, StringComparison.Ordinal) &&
                final[DosPrefix.Length..].Equals(path, StringComparison.OrdinalIgnoreCase);
        }
        finally { ArrayPool<char>.Shared.Return(buffer); }
    }

    // Follow links ONLY to identify a directory to exclude, never an operand or a grant.
    internal static string? FinalDirectory(string path)
    {
        using var handle = Open(path, 0);
        if (handle.IsInvalid) return null;
        var buffer = ArrayPool<char>.Shared.Rent(Math.Max(512, path.Length + DosPrefix.Length + 1));
        try
        {
            var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0);
            if (length >= buffer.Length)
            {
                var larger = ArrayPool<char>.Shared.Rent(checked((int)length));
                ArrayPool<char>.Shared.Return(buffer);
                buffer = larger;
                length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0);
            }
            if (length <= DosPrefix.Length || length >= buffer.Length) return null;
            ReadOnlySpan<char> final = buffer.AsSpan(0, (int)length);
            if (!final.StartsWith(DosPrefix, StringComparison.Ordinal)) return null;
            return new string(buffer, DosPrefix.Length, (int)length - DosPrefix.Length);
        }
        finally { ArrayPool<char>.Shared.Return(buffer); }
    }

    private static SafeFileHandle Open(string path, uint flags) => CreateFileW(path, 0,
        FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero, FileMode.Open, BackupSemantics | flags, IntPtr.Zero);

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        public FileAttributes Attributes;
        public FILETIME Creation, LastAccess, LastWrite;
        public uint VolumeSerial, SizeHigh, SizeLow, NumberOfLinks, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share,
        IntPtr security, FileMode mode, uint flags, IntPtr template);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation info);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, [Out] char[] buffer, uint size, uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint QueryDosDeviceW(string name, [Out] char[] buffer, uint size);
}
