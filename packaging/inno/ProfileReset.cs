// Built with the Windows .NET Framework compiler. No installed Buddy runtime is required.
using System;
using System.IO;

internal static class ProfileReset
{
    private static FileAttributes? Attributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    // Reject redirections above an operation. Never follow directory links in the profile.
    private static void RequirePlainParents(string directory)
    {
        for (var d = new DirectoryInfo(directory); d != null; d = d.Parent)
        {
            var attr = Attributes(d.FullName);
            if (attr.HasValue && ((attr.Value & FileAttributes.ReparsePoint) != 0 || (attr.Value & FileAttributes.Directory) == 0))
                throw new IOException("Redirected or invalid directory");
        }
    }

    private static void RemoveEntry(string path)
    {
        var attr = File.GetAttributes(path);
        if ((attr & FileAttributes.Directory) != 0)
        {
            if ((attr & FileAttributes.ReparsePoint) == 0)
                foreach (var entry in Directory.GetFileSystemEntries(path)) RemoveEntry(entry);
            Directory.Delete(path, false);
        }
        else File.Delete(path);
    }

    public static int Main(string[] args)
    {
        try
        {
            var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            if (args.Length != 1 || String.IsNullOrEmpty(roaming) || String.IsNullOrEmpty(documents)) return 2;
            var profile = Path.Combine(roaming, "BrainstormBuddy");
            if (!String.Equals(profile, args[0], StringComparison.OrdinalIgnoreCase)) return 2;
            RequirePlainParents(profile);
            if (!Attributes(profile).HasValue) return 0;
            var backupDir = Path.Combine(documents, "BrainstormBuddy");
            if ((backupDir + "\\").StartsWith(profile + "\\", StringComparison.OrdinalIgnoreCase) ||
                (profile + "\\").StartsWith(backupDir + "\\", StringComparison.OrdinalIgnoreCase)) return 3;
            var config = Path.Combine(profile, "config.json");
            var attr = Attributes(config);
            if (attr.HasValue)
            {
                if ((attr.Value & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) return 3;
                RequirePlainParents(backupDir);
                Directory.CreateDirectory(backupDir);
                File.Copy(config, Path.Combine(backupDir, "config.backup-" + Guid.NewGuid().ToString("N") + ".json"), false);
            }
            RemoveEntry(profile);
            return Attributes(profile).HasValue ? 4 : 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex.GetType().Name); return 1; }
    }
}
