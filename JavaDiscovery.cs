using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace XyMcLauncher;

public static class JavaDiscovery
{
    public sealed record JavaInfo(string Path, string Version)
    {
        public override string ToString() => $"Java {Version}  ·  {Path}";
    }

    public static async Task<JavaInfo> InspectAsync(string path)
    {
        try
        {
            string executable = System.IO.Path.GetFileName(path).Equals("javaw.exe", StringComparison.OrdinalIgnoreCase)
                ? System.IO.Path.Combine(System.IO.Path.GetDirectoryName(path)!, "java.exe") : path;
            using var process = Process.Start(new ProcessStartInfo(executable, "-version")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true
            }) ?? throw new IOException("Java 无法启动");
            var error = process.StandardError.ReadToEndAsync();
            var output = process.StandardOutput.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try { await process.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException) { try { process.Kill(true); } catch { } throw; }
            string text = await error + await output;
            var match = Regex.Match(text, "version\\s+\"([^\"]+)\"");
            return new JavaInfo(path, match.Success ? match.Groups[1].Value : "版本未知");
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or OperationCanceledException or UnauthorizedAccessException or InvalidOperationException)
        {
            return new JavaInfo(path, "检测失败");
        }
    }

    public static IReadOnlyList<string> Find()
    {
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            try
            {
                string full = Path.GetFullPath(Environment.ExpandEnvironmentVariables(path.Trim('"')));
                if (File.Exists(full)) found.Add(full);
            }
            catch (Exception) { }
        }
        void AddHome(string? home)
        {
            if (string.IsNullOrWhiteSpace(home)) return;
            Add(Path.Combine(home, "bin", "javaw.exe"));
            Add(Path.Combine(home, "bin", "java.exe"));
        }

        AddHome(Environment.GetEnvironmentVariable("JAVA_HOME"));
        string minecraft = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), ".minecraft");
        foreach (string runtimeDir in new[] { Path.Combine(minecraft, "runtime"), Path.Combine(minecraft, "cache", "java") })
        {
            if (!Directory.Exists(runtimeDir)) continue;
            var queue = new Queue<(string Path, int Depth)>();
            queue.Enqueue((runtimeDir, 0));
            while (queue.Count > 0)
            {
                var (directory, depth) = queue.Dequeue();
                AddHome(directory);
                if (depth >= 4) continue;
                try
                {
                    foreach (string child in Directory.EnumerateDirectories(directory))
                        if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) == 0)
                            queue.Enqueue((child, depth + 1));
                }
                catch (UnauthorizedAccessException) { }
                catch (IOException) { }
            }
        }
        foreach (string dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            if (string.IsNullOrWhiteSpace(dir)) continue;
            Add(Path.Combine(dir.Trim('"'), "javaw.exe"));
            Add(Path.Combine(dir.Trim('"'), "java.exe"));
        }

        foreach (string baseDir in new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs")
        }.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(baseDir)) continue;
            foreach (string vendor in new[] { "Java", "Eclipse Adoptium", "Microsoft", "Zulu", "BellSoft", "Amazon Corretto", "Semeru", "jdk" })
            {
                string vendorDir = Path.Combine(baseDir, vendor);
                if (!Directory.Exists(vendorDir)) continue;
                try
                {
                    AddHome(vendorDir);
                    foreach (string child in Directory.EnumerateDirectories(vendorDir))
                        AddHome(child);
                }
                catch (UnauthorizedAccessException) { }
                catch (IOException) { }
            }
        }

        foreach (string keyName in new[] { @"SOFTWARE\JavaSoft\JDK", @"SOFTWARE\JavaSoft\Java Runtime Environment", @"SOFTWARE\Microsoft\JDK" })
        {
            foreach (RegistryView view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                try
                {
                    using var key = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view).OpenSubKey(keyName);
                    if (key == null) continue;
                    AddHome(key.GetValue("JavaHome") as string);
                    foreach (string version in key.GetSubKeyNames())
                    {
                        using var subkey = key.OpenSubKey(version);
                        AddHome(subkey?.GetValue("JavaHome") as string);
                    }
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { }
            }
        }
        return found.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();
    }
}
