using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace XyMcLauncher;

internal static class ForgeInstaller
{
    public static async Task<string> InstallAsync(string root, string game, string installer, string java, IProgress<string> progress, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(java))
        {
            using var baseProfile = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(root, "versions", game, game + ".json")));
            int required = baseProfile.RootElement.TryGetProperty("javaVersion", out var javaVersion) ? javaVersion.GetProperty("majorVersion").GetInt32() : 8;
            var candidates = await Task.WhenAll((await Task.Run(JavaDiscovery.Find)).Where(path => Path.GetFileName(path).Equals("java.exe", StringComparison.OrdinalIgnoreCase)).Select(JavaDiscovery.InspectAsync));
            java = candidates.Select(candidate => new { candidate.Path, Major = JavaMajor(candidate.Version) })
                .Where(candidate => candidate.Major >= required).OrderBy(candidate => candidate.Major)
                .Select(candidate => candidate.Path).FirstOrDefault()
                ?? throw new InvalidOperationException($"没有找到 Java {required} 或更高版本，请在设置中选择。");
        }
        if (Path.GetFileName(java).Equals("javaw.exe", StringComparison.OrdinalIgnoreCase))
            java = Path.Combine(Path.GetDirectoryName(java)!, "java.exe");
        if (!File.Exists(java)) throw new FileNotFoundException("找不到 Java，请在设置中选择 java.exe。");
        progress.Report("安装器使用 Java：" + java);
        string stage = Path.Combine(root, "XyMcLauncher", "staging", Guid.NewGuid().ToString("N"));
        string baseDirectory = Path.Combine(stage, "versions", game);
        Directory.CreateDirectory(baseDirectory);
        File.Copy(Path.Combine(root, "versions", game, game + ".json"), Path.Combine(baseDirectory, game + ".json"));
        File.Copy(Path.Combine(root, "versions", game, game + ".jar"), Path.Combine(baseDirectory, game + ".jar"));
        await File.WriteAllTextAsync(Path.Combine(stage, "launcher_profiles.json"), "{\"profiles\":{}}");
        var start = new ProcessStartInfo(java)
        {
            WorkingDirectory = stage, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.ArgumentList.Add("-Djava.awt.headless=true");
        start.ArgumentList.Add("-jar");
        start.ArgumentList.Add(Path.GetFullPath(installer));
        start.ArgumentList.Add("--installClient");
        start.ArgumentList.Add(Path.GetFullPath(stage));
        progress.Report("正在运行加载器安装器，可能需要几分钟…");
        using var process = Process.Start(start) ?? throw new IOException("无法启动加载器安装器。");
        var stdout = CaptureAsync(process.StandardOutput, progress);
        var stderr = CaptureAsync(process.StandardError, progress);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(15));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            try { process.Kill(true); } catch { }
            await process.WaitForExitAsync();
            if (cancellationToken.IsCancellationRequested) throw;
            throw new TimeoutException("安装器运行超过 15 分钟，已停止。");
        }
        string log = await stdout + Environment.NewLine + await stderr;
        if (process.ExitCode != 0) throw new InvalidOperationException($"安装器退出码 {process.ExitCode}。{log[^Math.Min(log.Length, 1200)..]}");
        string versions = Path.Combine(stage, "versions");
        var profiles = Directory.GetDirectories(versions).Where(path => !Path.GetFileName(path).Equals(game, StringComparison.OrdinalIgnoreCase))
            .Where(path => File.Exists(Path.Combine(path, Path.GetFileName(path) + ".json"))).ToArray();
        if (profiles.Length != 1) throw new InvalidDataException("安装器没有生成唯一的加载器版本配置。");
        string id = Path.GetFileName(profiles[0]);
        using (var doc = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(profiles[0], id + ".json"))))
        {
            if (!doc.RootElement.TryGetProperty("inheritsFrom", out var parent) || parent.GetString() != game)
                throw new InvalidDataException("安装器生成的版本与所选原版不匹配。");
        }
        string destination = Path.Combine(root, "versions", id);
        if (Directory.Exists(destination)) throw new IOException("该加载器版本已存在，未覆盖已有配置。");
        string libraries = Path.Combine(stage, "libraries");
        if (Directory.Exists(libraries)) CopyNewFiles(libraries, Path.Combine(root, "libraries"));
        CopyNewFiles(profiles[0], destination);
        return id;
    }

    private static int JavaMajor(string version)
    {
        var match = System.Text.RegularExpressions.Regex.Match(version, @"\A(?:1\.)?(\d+)");
        return match.Success && int.TryParse(match.Groups[1].Value, out int value) ? value : 0;
    }

    private static async Task<string> CaptureAsync(StreamReader reader, IProgress<string> progress)
    {
        var tail = new System.Text.StringBuilder();
        string? line;
        while ((line = await reader.ReadLineAsync()) != null)
        {
            if (!string.IsNullOrWhiteSpace(line)) progress.Report(line.Length > 220 ? line[..220] : line);
            tail.AppendLine(line);
            if (tail.Length > 4000) tail.Remove(0, tail.Length - 4000);
        }
        return tail.ToString();
    }

    private static void CopyNewFiles(string source, string destination)
    {
        foreach (string file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(source, file);
            string target = Path.Combine(destination, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            if (!File.Exists(target)) File.Copy(file, target, false);
            else if (!System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(file)).AsSpan()
                .SequenceEqual(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(target))))
                throw new IOException("已有文件与安装器文件不同，未覆盖：" + target);
        }
    }
}
