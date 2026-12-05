using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Diagnostics;
using System.Buffers;

namespace XyMcLauncher;

public sealed record InstallProgress(int Completed, int Total, string Current, long Bytes = 0, double BytesPerSecond = 0);

public sealed class MinecraftInstaller
{
    private static readonly HttpClient Http = new(new DownloadSourceHandler()) { Timeout = TimeSpan.FromMinutes(5) };
    private readonly string _root;
    private readonly bool _mirror;
    private readonly int _parallelDownloads;
    private long _received;
    private readonly Stopwatch _clock = new();
    private Action? _report;
    private long _lastReport;

    public MinecraftInstaller(string root, bool mirror, int parallelDownloads = 4)
    {
        _root = Path.GetFullPath(root);
        _mirror = mirror;
        _parallelDownloads = Math.Clamp(parallelDownloads, 1, 16);
    }

    public async Task InstallAsync(VersionInfo version, IProgress<InstallProgress> progress, CancellationToken cancellationToken = default)
    {
        _clock.Restart();
        _received = 0;
        _lastReport = 0;
        progress.Report(new InstallProgress(0, 0, "读取版本配置"));
        if (version.Id.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || version.Id is "." or ".." || version.Id.Contains('/') || version.Id.Contains('\\'))
            throw new InvalidDataException("版本名称包含非法路径字符。");

        string versionDir = Path.Combine(_root, "versions", version.Id);
        string versionJson = Path.Combine(versionDir, version.Id + ".json");
        await DownloadAsync(version.Url, versionJson, version.Sha1, cancellationToken);
        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(versionJson, cancellationToken));
        var root = doc.RootElement;
        if (root.TryGetProperty("inheritsFrom", out _))
            throw new NotSupportedException("此版本继承了其他版本，当前只支持独立的原版版本。");

        var jobs = new List<DownloadJob>();
        if (!root.TryGetProperty("downloads", out var downloads) || !downloads.TryGetProperty("client", out var client))
            throw new InvalidDataException("版本配置中缺少客户端文件。");
        AddJob(jobs, client, Path.Combine(versionDir, version.Id + ".jar"), "游戏客户端");

        if (!root.TryGetProperty("assetIndex", out var index))
            throw new InvalidDataException("版本配置中缺少资源索引。");
        string indexId = Required(index, "id");
        string indexPath = SafePath(_root, "assets", "indexes", indexId + ".json");
        await DownloadAsync(Required(index, "url"), indexPath, Required(index, "sha1"), cancellationToken);
        using (var assets = JsonDocument.Parse(await File.ReadAllTextAsync(indexPath, cancellationToken)))
        {
            foreach (var asset in assets.RootElement.GetProperty("objects").EnumerateObject())
            {
                string hash = Required(asset.Value, "hash");
                if (hash.Length != 40 || !hash.All(Uri.IsHexDigit))
                    throw new InvalidDataException("资源文件校验值无效。");
                jobs.Add(new DownloadJob("https://resources.download.minecraft.net/" + hash[..2] + "/" + hash,
                    SafePath(_root, "assets", "objects", hash[..2], hash), hash, asset.Name));
            }
        }

        if (root.TryGetProperty("libraries", out var libraries))
        {
            foreach (var library in libraries.EnumerateArray())
            {
                if (!AppliesToWindows(library)) continue;
                if (!library.TryGetProperty("downloads", out var libraryDownloads))
                    throw new NotSupportedException("此版本的依赖库格式尚不受支持：" + Required(library, "name"));
                if (libraryDownloads.TryGetProperty("artifact", out var artifact))
                    AddLibrary(jobs, artifact, "依赖库");
                if (libraryDownloads.TryGetProperty("classifiers", out var classifiers))
                {
                    string? classifier = WindowsClassifier(library);
                    if (classifier != null && classifiers.TryGetProperty(classifier, out var native))
                        AddLibrary(jobs, native, "本地依赖");
                }
            }
        }

        int completed = 0;
        progress.Report(new InstallProgress(completed, jobs.Count, "准备下载"));
        jobs = jobs.DistinctBy(job => job.Path, StringComparer.OrdinalIgnoreCase).ToList();
        _report = () =>
        {
            long now = Environment.TickCount64;
            long previous = Interlocked.Read(ref _lastReport);
            if (now - previous < 250 || Interlocked.CompareExchange(ref _lastReport, now, previous) != previous) return;
            long received = Interlocked.Read(ref _received);
            progress.Report(new InstallProgress(Volatile.Read(ref completed), jobs.Count,
                "下载与校验", received, received / Math.Max(0.1, _clock.Elapsed.TotalSeconds)));
        };
        var failures = new System.Collections.Concurrent.ConcurrentBag<string>();
        await Parallel.ForEachAsync(jobs, new ParallelOptions { MaxDegreeOfParallelism = _parallelDownloads, CancellationToken = cancellationToken }, async (job, token) =>
        {
            try
            {
                await DownloadAsync(job.Url, job.Path, job.Sha1, token);
                Interlocked.Increment(ref completed);
                _report();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception ex) { failures.Add(ex.Message); }
        });
        if (!failures.IsEmpty) throw new IOException($"{failures.Count} 个文件下载失败。{failures.First()}");
        progress.Report(new InstallProgress(completed, jobs.Count, "安装完成"));
    }

    private void AddLibrary(List<DownloadJob> jobs, JsonElement item, string name)
    {
        jobs.Add(new DownloadJob(Required(item, "url"),
            SafePath(_root, "libraries", Required(item, "path").Replace('/', Path.DirectorySeparatorChar)),
            Required(item, "sha1"), name));
    }

    private static void AddJob(List<DownloadJob> jobs, JsonElement item, string path, string name) =>
        jobs.Add(new DownloadJob(Required(item, "url"), path, Required(item, "sha1"), name));

    private static string Required(JsonElement element, string name) =>
        element.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString() ?? throw new InvalidDataException($"缺少 {name}。")
            : throw new InvalidDataException($"缺少 {name}。");

    private static string SafePath(string root, params string[] parts)
    {
        string path = Path.GetFullPath(Path.Combine(new[] { root }.Concat(parts).ToArray()));
        if (!path.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("下载文件路径超出游戏目录。");
        return path;
    }

    internal static bool AppliesToWindows(JsonElement library)
    {
        if (!library.TryGetProperty("rules", out var rules)) return true;
        bool allowed = false;
        foreach (var rule in rules.EnumerateArray())
        {
            bool matches = true;
            if (rule.TryGetProperty("os", out var os))
                matches = os.TryGetProperty("name", out var name) && name.GetString() == "windows"
                    && (!os.TryGetProperty("arch", out var arch) || arch.GetString() == (Environment.Is64BitOperatingSystem ? "x86_64" : "x86"));
            if (rule.TryGetProperty("features", out _)) matches = false;
            if (matches && rule.TryGetProperty("os", out var versionOs) && versionOs.TryGetProperty("version", out var osVersion))
                matches = System.Text.RegularExpressions.Regex.IsMatch(Environment.OSVersion.Version.ToString(), osVersion.GetString()!);
            if (matches) allowed = Required(rule, "action") == "allow";
        }
        return allowed;
    }

    internal static string? WindowsClassifier(JsonElement library)
    {
        if (!library.TryGetProperty("natives", out var natives) || !natives.TryGetProperty("windows", out var value)) return null;
        return value.GetString()?.Replace("${arch}", Environment.Is64BitOperatingSystem ? "64" : "32");
    }

    private async Task DownloadAsync(string url, string path, string sha1, CancellationToken token)
    {
        if (sha1.Length != 40 || !sha1.All(Uri.IsHexDigit))
            throw new InvalidDataException("下载文件的 SHA-1 校验值无效。");
        if (File.Exists(path) && await MatchesHashAsync(path, sha1, token)) return;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        Exception? lastError = null;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using var response = await Http.GetAsync(RewriteUrl(url), HttpCompletionOption.ResponseHeadersRead, token);
                response.EnsureSuccessStatusCode();
                await using (var source = await response.Content.ReadAsStreamAsync(token))
                await using (var target = File.Create(temp))
                {
                    byte[] buffer = ArrayPool<byte>.Shared.Rent(65536);
                    try
                    {
                        int read;
                        while ((read = await source.ReadAsync(buffer.AsMemory(0, 65536), token)) != 0)
                        {
                            await target.WriteAsync(buffer.AsMemory(0, read), token);
                            Interlocked.Add(ref _received, read);
                            _report?.Invoke();
                        }
                    }
                    finally { ArrayPool<byte>.Shared.Return(buffer); }
                }
                if (!await MatchesHashAsync(temp, sha1, token))
                    throw new InvalidDataException("文件 SHA-1 校验失败：" + url);
                File.Move(temp, path, true);
                return;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or TaskCanceledException)
            {
                lastError = ex;
                if (attempt < 2) await Task.Delay(TimeSpan.FromSeconds(attempt + 1), token);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
        throw new IOException("下载失败：" + url, lastError);
    }

    private string RewriteUrl(string url)
    {
        if (!_mirror) return url;
        var uri = new Uri(url);
        string host = uri.Host.ToLowerInvariant();
        string? path = host switch
        {
            "libraries.minecraft.net" => "/maven" + uri.AbsolutePath,
            "piston-meta.mojang.com" or "launchermeta.mojang.com" or "piston-data.mojang.com" or "launcher.mojang.com" => uri.AbsolutePath,
            "resources.download.minecraft.net" => "/assets" + uri.AbsolutePath,
            _ => null
        };
        return path is null ? url : "https://bmclapi2.bangbang93.com" + path + uri.Query;
    }

    private static async Task<bool> MatchesHashAsync(string path, string expected, CancellationToken token)
    {
        await using var stream = File.OpenRead(path);
        byte[] actual = await SHA1.HashDataAsync(stream, token);
        return Convert.ToHexString(actual).Equals(expected, StringComparison.OrdinalIgnoreCase);
    }

    private sealed record DownloadJob(string Url, string Path, string Sha1, string Name);
}
