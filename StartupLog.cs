using System;
using System.IO;

namespace XyMcLauncher;

internal static class StartupLog
{
    internal static void Write(string message)
    {
        try
        {
            string folder;
            try { folder = Windows.Storage.ApplicationData.Current.LocalFolder.Path; }
            catch { folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "XyMcLauncher"); }
            Directory.CreateDirectory(folder);
            File.AppendAllText(Path.Combine(folder, "startup.log"),
                $"{DateTimeOffset.Now:O} {message}{Environment.NewLine}");
        }
        catch { }
    }
}
