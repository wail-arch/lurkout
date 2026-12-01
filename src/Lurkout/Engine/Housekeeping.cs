using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace Lurkout.Engine;

/// <summary>
/// The portable Lurkout.exe unpacks a few of WPF's own parts (about 9 MB) once per version, into
/// %TEMP%\.net\Lurkout\&lt;id&gt;, and .NET never removes the folders of older versions. This removes
/// them, leaving the one in use and any still used by another running copy.
/// </summary>
static class Housekeeping
{
    public static void RemoveOldUnpackedCopies()
    {
        try
        {
            // Where this copy's parts were unpacked: the folder WPF's renderer was loaded from.
            var module = GetModuleHandle("wpfgfx_cor3.dll");
            if (module == IntPtr.Zero) return;
            var path = new StringBuilder(1024);
            if (GetModuleFileName(module, path, path.Capacity) == 0) return;
            string? current = Path.GetDirectoryName(path.ToString());
            string? parent = current is null ? null : Path.GetDirectoryName(current);
            string? root = parent is null ? null : Path.GetDirectoryName(parent);
            if (current is null || parent is null || root is null) return;
            bool unpacked = string.Equals(Path.GetFileName(parent), "Lurkout", StringComparison.OrdinalIgnoreCase)
                            && string.Equals(Path.GetFileName(root), ".net", StringComparison.OrdinalIgnoreCase);
            if (!unpacked) return;   // a normal build keeps these parts next to Lurkout.exe

            foreach (var dir in Directory.EnumerateDirectories(parent))
            {
                if (string.Equals(dir, current, StringComparison.OrdinalIgnoreCase)) continue;
                if (InUse(Path.Combine(dir, "wpfgfx_cor3.dll"))) continue;   // another Lurkout is running from it
                try
                {
                    Directory.Delete(dir, recursive: true);
                    Log.Write("tidy", $"removed an older version's unpacked parts ({Path.GetFileName(dir)})");
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>A loaded program part can't be opened for writing; a file nobody uses can.</summary>
    static bool InUse(string file)
    {
        if (!File.Exists(file)) return false;
        try
        {
            using (File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
            return false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return true; }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr GetModuleHandle(string name);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern int GetModuleFileName(IntPtr module, StringBuilder path, int size);
}
