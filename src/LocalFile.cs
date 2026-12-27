using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;

namespace QingYi
{
    internal static class LocalFile
    {
        const int ReplaceExisting = 1, CopyAllowed = 2, WriteThrough = 8;

        [DllImport("kernel32.dll", EntryPoint = "MoveFileExW", CharSet = CharSet.Unicode,
            ExactSpelling = true, SetLastError = true)]
        static extern bool MoveFileEx(string source, string destination, int flags);

        public static string PrepareProfile(string folder, string legacy)
        {
            var settings = Path.Combine(folder, "settings.bin");
            var migrated = Path.Combine(folder, ".migrated-v1");
            if (File.Exists(migrated)) return settings;
            if (!Directory.Exists(folder))
            {
                var info = Directory.CreateDirectory(folder);
                info.Attributes |= FileAttributes.Hidden;
            }
            // Import the ledger and any pending snapshot together. Never add two
            // cumulative copies, or replace a ledger already present here.
            foreach (var name in new[] { "usage.json", "usage.json.tmp" })
            {
                var source = Path.Combine(legacy, name);
                var target = Path.Combine(folder, name);
                if (File.Exists(source) && !File.Exists(target))
                {
                    Write(target + ".import", File.ReadAllBytes(source));
                    File.Move(target + ".import", target);
                }
            }
            var previous = Path.Combine(legacy, "settings.bin");
            if (!File.Exists(settings) && File.Exists(previous) &&
                !MoveFileEx(previous, settings, CopyAllowed | WriteThrough))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            // Clearing the key must never re-import an older configuration.
            Write(migrated, new byte[0]);
            return settings;
        }

        public static void Write(string path, byte[] data)
        {
            using (var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                stream.Write(data, 0, data.Length);
                stream.Flush(true);
            }
        }

        public static void Publish(string pending, string path)
        {
            // Some encrypted profile directories reject ReplaceFile and report
            // ERROR_NOT_SAME_DEVICE even for two files in the same directory.
            if (!MoveFileEx(pending, path, ReplaceExisting | CopyAllowed | WriteThrough))
                throw new Win32Exception(Marshal.GetLastWin32Error());
        }
    }
}
