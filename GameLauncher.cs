using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace XyMcLauncher;

internal static class GameLauncher
{
    public static async Task<Process> StartAsync(string root, string id, string java, int memory, string username, MinecraftSession? account = null)
    {
        if (account == null && !new Windows.Globalization.GeographicRegion().CodeTwoLetter.Equals("CN", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("离线账户仅在 Windows 国家或地区设置为中国时可用。");
        if (!Regex.IsMatch(username, "^[A-Za-z0-9_]{1,16}$"))
            throw new InvalidOperationException("离线玩家名需为 1～16 位英文字母、数字或下划线。");
        var (resolved, clientVersion) = VersionInheritance.Resolve(root, id);
        using var doc = JsonDocument.Parse(resolved.ToJsonString());
        var version = doc.RootElement;
        if (string.IsNullOrWhiteSpace(java)) java = await FindJavaAsync(version);
        java = ConsoleJava(java);
        var detected = await ProbeAsync(java);
        int required = version.TryGetProperty("javaVersion", out var javaVersion) ? javaVersion.GetProperty("majorVersion").GetInt32() : 8;
        if (detected < required) throw new InvalidOperationException($"此版本至少需要 Java {required}，当前为 Java {detected}。请在设置中选择正确版本。");

        string natives = Path.Combine(root, "versions", id, "natives");
        Directory.CreateDirectory(natives);
        var classpath = new List<string>();
        foreach (var library in version.GetProperty("libraries").EnumerateArray())
        {
            if (!MinecraftInstaller.AppliesToWindows(library)) continue;
            if (!library.TryGetProperty("downloads", out var downloads))
            {
                string[] coords = (library.GetProperty("name").GetString() ?? "").Split(':');
                if (coords.Length != 3 || coords.Any(c => !Regex.IsMatch(c, @"\A[A-Za-z0-9_.+-]+\z")))
                    throw new NotSupportedException("不支持此版本的依赖格式。");
                string relative = coords[0].Replace('.', '/') + "/" + coords[1] + "/" + coords[2] + "/" + coords[1] + "-" + coords[2] + ".jar";
                string fabricLibrary = SafePath(root, "libraries/" + relative);
                if (!File.Exists(fabricLibrary)) throw new FileNotFoundException("缺少依赖，请重新安装：" + fabricLibrary);
                classpath.Add(fabricLibrary);
                continue;
            }
            if (downloads.TryGetProperty("artifact", out var artifact))
            {
                string path = SafePath(root, "libraries/" + artifact.GetProperty("path").GetString());
                if (!File.Exists(path)) throw new FileNotFoundException("缺少依赖，请重新安装修复：" + path);
                classpath.Add(path);
            }
            string? classifier = MinecraftInstaller.WindowsClassifier(library);
            if (classifier == null || !downloads.TryGetProperty("classifiers", out var classifiers) || !classifiers.TryGetProperty(classifier, out var native)) continue;
            string archive = SafePath(root, "libraries/" + native.GetProperty("path").GetString());
            using var zip = ZipFile.OpenRead(archive);
            foreach (var entry in zip.Entries)
            {
                if (entry.FullName.StartsWith("META-INF/", StringComparison.OrdinalIgnoreCase) || entry.FullName.EndsWith("/")) continue;
                if (library.TryGetProperty("extract", out var extract) && extract.TryGetProperty("exclude", out var excludes)
                    && excludes.EnumerateArray().Any(ex => entry.FullName.StartsWith(ex.GetString()!, StringComparison.Ordinal))) continue;
                string destination = SafePath(natives, entry.FullName);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                entry.ExtractToFile(destination, true);
            }
        }
        string jar = Path.Combine(root, "versions", clientVersion, clientVersion + ".jar");
        if (!File.Exists(jar)) throw new FileNotFoundException("游戏客户端不存在，请重新安装。");
        ApplyInitialLanguage(root);
        classpath.Add(jar);
        byte[] uuid = MD5.HashData(Encoding.UTF8.GetBytes("OfflinePlayer:" + username));
        uuid[6] = (byte)((uuid[6] & 15) | 48);
        uuid[8] = (byte)((uuid[8] & 63) | 128);
        var replacements = new Dictionary<string, string>
        {
            ["auth_player_name"] = username, ["version_name"] = id, ["game_directory"] = root,
            ["assets_root"] = Path.Combine(root, "assets"), ["assets_index_name"] = version.GetProperty("assetIndex").GetProperty("id").GetString()!,
            ["auth_uuid"] = account?.Id ?? Convert.ToHexString(uuid).ToLowerInvariant(), ["auth_access_token"] = account?.AccessToken ?? "0",
            ["auth_session"] = account?.AccessToken ?? "0", ["user_type"] = account == null ? "legacy" : "msa", ["version_type"] = "XyMc",
            ["user_properties"] = "{}", ["natives_directory"] = natives, ["launcher_name"] = "XyMcLauncher",
            ["launcher_version"] = "1.0", ["classpath"] = string.Join(Path.PathSeparator, classpath),
            ["library_directory"] = Path.Combine(root, "libraries"), ["classpath_separator"] = Path.PathSeparator.ToString(),
            ["auth_xuid"] = "", ["clientid"] = ""
        };
        string Expand(string arg) => Regex.Replace(arg, @"\$\{([^}]+)\}", m => replacements.TryGetValue(m.Groups[1].Value, out string? value)
            ? value : throw new NotSupportedException("不支持的启动参数：" + m.Value));
        var start = new ProcessStartInfo(java) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8, CreateNoWindow = true, WorkingDirectory = root };
        start.ArgumentList.Add("-Xmx" + memory + "M");
        start.ArgumentList.Add("-Dfile.encoding=UTF-8");
        start.ArgumentList.Add("-Dstdout.encoding=UTF-8");
        start.ArgumentList.Add("-Dstderr.encoding=UTF-8");
        if (version.TryGetProperty("arguments", out var arguments))
        {
            foreach (string arg in Arguments(arguments.GetProperty("jvm"))) start.ArgumentList.Add(Expand(arg));
            start.ArgumentList.Add(version.GetProperty("mainClass").GetString()!);
            foreach (string arg in Arguments(arguments.GetProperty("game"))) start.ArgumentList.Add(Expand(arg));
        }
        else
        {
            start.ArgumentList.Add("-Djava.library.path=" + natives);
            start.ArgumentList.Add("-cp");
            start.ArgumentList.Add(replacements["classpath"]);
            start.ArgumentList.Add(version.GetProperty("mainClass").GetString()!);
            foreach (Match match in Regex.Matches(version.GetProperty("minecraftArguments").GetString()!, "\"[^\"]*\"|\\S+"))
                start.ArgumentList.Add(Expand(match.Value.Trim('"')));
        }
        return Process.Start(start) ?? throw new IOException("无法创建 Java 进程。");
    }

    private static void ApplyInitialLanguage(string root)
    {
        string path = Path.Combine(root, "options.txt");
        if (File.Exists(path)) return;
        string name = System.Globalization.CultureInfo.CurrentUICulture.Name;
        string language = name.StartsWith("zh", StringComparison.OrdinalIgnoreCase)
            ? name.Contains("Hant", StringComparison.OrdinalIgnoreCase) || name.EndsWith("-TW", StringComparison.OrdinalIgnoreCase) || name.EndsWith("-HK", StringComparison.OrdinalIgnoreCase) ? "zh_tw" : "zh_cn"
            : name.Replace('-', '_').ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(language)) language = "en_us";
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        using var writer = new StreamWriter(file, new UTF8Encoding(false));
        writer.WriteLine("lang:" + language);
    }

    private static IEnumerable<string> Arguments(JsonElement list)
    {
        foreach (var item in list.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String) { yield return item.GetString()!; continue; }
            if (!MinecraftInstaller.AppliesToWindows(item)) continue;
            var value = item.GetProperty("value");
            if (value.ValueKind == JsonValueKind.String) yield return value.GetString()!;
            else foreach (var arg in value.EnumerateArray()) yield return arg.GetString()!;
        }
    }

    private static string SafePath(string root, string relative)
    {
        string path = Path.GetFullPath(Path.Combine(root, relative));
        if (!path.StartsWith(Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("依赖路径无效。");
        return path;
    }

    private static string ConsoleJava(string java) => Path.GetFileName(java).Equals("javaw.exe", StringComparison.OrdinalIgnoreCase)
        ? Path.Combine(Path.GetDirectoryName(java)!, "java.exe") : java;

    private static async Task<int> ProbeAsync(string java)
    {
        using var process = Process.Start(new ProcessStartInfo(java, "-version") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true })
            ?? throw new IOException("无法检测 Java。");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEndAsync();
        try { await process.WaitForExitAsync(timeout.Token); }
        catch { if (!process.HasExited) process.Kill(true); throw; }
        string text = await error + await output;
        var match = Regex.Match(text, @"version ""(?:1\.)?(\d+)");
        if (!match.Success) throw new IOException("无法识别 Java 版本：" + text);
        return int.Parse(match.Groups[1].Value);
    }

    private static async Task<string> FindJavaAsync(JsonElement version)
    {
        int required = version.TryGetProperty("javaVersion", out var jv) ? jv.GetProperty("majorVersion").GetInt32() : 8;
        foreach (string path in await Task.Run(JavaDiscovery.Find))
        {
            try { if (await ProbeAsync(ConsoleJava(path)) == required) return path; }
            catch { }
        }
        throw new InvalidOperationException($"未发现 Java {required}，请在设置中手动选择。");
    }
}
