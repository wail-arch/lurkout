using System.IO;

namespace Lurkout.Engine;

/// <summary>
/// A small text log at %LOCALAPPDATA%\Lurkout\lurkout.log, for finding out why something did not
/// happen. It records events and errors, never personal content, and is cut back when it passes 256 KB.
/// </summary>
static class Log
{
    static readonly object Gate = new();
    public static readonly string Path = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Lurkout", "lurkout.log");

    public static void Write(string area, string message)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
                if (File.Exists(Path) && new FileInfo(Path).Length > 256 * 1024)
                    File.WriteAllLines(Path, File.ReadLines(Path).TakeLast(500));
                File.AppendAllText(Path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}  {area,-6} {message}{Environment.NewLine}");
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
