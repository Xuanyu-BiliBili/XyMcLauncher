using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace XyMcLauncher;

public sealed record LoaderInstaller(string Version, string Url, string? ChecksumUrl)
{
    public override string ToString() => Version;
}

internal static class LoaderDownloads
{
    private static readonly HttpClient Http = new(new DownloadSourceHandler()) { Timeout = TimeSpan.FromSeconds(45) };

    public static async Task<IReadOnlyList<LoaderInstaller>> GetAsync(string type, string minecraft, bool mirror = false)
    {
        if (!Regex.IsMatch(minecraft, @"^[A-Za-z0-9._-]{1,60}$")) throw new ArgumentException("请输入有效的 Minecraft 版本。");
        if (type == "Fabric")
        {
            string fabricMetadata = (mirror ? "https://bmclapi2.bangbang93.com/fabric-meta" : "https://meta.fabricmc.net") + "/v2/versions/loader/" + Uri.EscapeDataString(minecraft);
            using var json = JsonDocument.Parse(await Http.GetStringAsync(fabricMetadata));
            return json.RootElement.EnumerateArray().Where(x => x.GetProperty("loader").GetProperty("stable").GetBoolean())
                .Select(x => new LoaderInstaller(x.GetProperty("loader").GetProperty("version").GetString()!, "", null)).ToArray();
        }
        bool legacyNeo = type == "NeoForge" && minecraft == "1.20.1";
        string repo = type == "Forge"
            ? "https://maven.minecraftforge.net/net/minecraftforge/forge/"
            : "https://maven.neoforged.net/releases/net/neoforged/" + (legacyNeo ? "forge/" : "neoforge/");
        if (mirror) repo = type == "Forge"
            ? "https://bmclapi2.bangbang93.com/maven/net/minecraftforge/forge/"
            : "https://bmclapi2.bangbang93.com/maven/net/neoforged/" + (legacyNeo ? "forge/" : "neoforge/");
        string xml = await Http.GetStringAsync(repo + "maven-metadata.xml");
        var metadata = XDocument.Parse(xml);
        var result = new List<LoaderInstaller>();
        foreach (var item in metadata.Descendants("version"))
        {
            string version = item.Value;
            if (!Regex.IsMatch(version, @"^[A-Za-z0-9._+-]+$")) continue;
            bool matches = type == "Forge" ? version.StartsWith(minecraft + "-", StringComparison.OrdinalIgnoreCase)
                : legacyNeo ? version.StartsWith("1.20.1-47.", StringComparison.OrdinalIgnoreCase)
                : NeoForgeMatches(minecraft, version);
            if (!matches) continue;
            string artifact = type == "Forge" || legacyNeo ? "forge" : "neoforge";
            string url = repo + version + "/" + artifact + "-" + version + "-installer.jar";
            result.Add(new LoaderInstaller(version, url, url + ".sha1"));
        }
        result.Reverse();
        return result;
    }

    private static bool NeoForgeMatches(string minecraft, string version)
    {
        var parts = minecraft.Split('.');
        if (parts.Length < 2 || !int.TryParse(parts[0], out int major) || !int.TryParse(parts[1], out _)) return false;
        if (major >= 26) return version.StartsWith(parts[0] + "." + parts[1] + ".", StringComparison.OrdinalIgnoreCase);
        if (major != 1) return false;
        string patch = parts.Length > 2 && int.TryParse(parts[2], out _) ? parts[2] : "0";
        return version.StartsWith(parts[1] + "." + patch + ".", StringComparison.OrdinalIgnoreCase);
    }

    public static async Task<string> DownloadAsync(LoaderInstaller installer, string directory, bool mirror = false)
    {
        var uri = new Uri(installer.Url);
        if (uri.Scheme != "https" || !(uri.Host is "meta.fabricmc.net" or "maven.fabricmc.net" or "maven.minecraftforge.net" or "maven.neoforged.net" or "bmclapi2.bangbang93.com"))
            throw new InvalidDataException("安装器地址不受支持。");
        if (mirror && uri.Host == "maven.fabricmc.net")
            uri = new Uri("https://bmclapi2.bangbang93.com/maven" + uri.AbsolutePath);
        string filename = Path.GetFileName(uri.LocalPath);
        if (!filename.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) || filename.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new InvalidDataException("安装器文件名无效。");
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, filename);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            string checksumUrl = uri.ToString() + ".sha1";
            string checksum = (await Http.GetStringAsync(checksumUrl)).Trim().Split(' ', '\r', '\n')[0];
            if (!Regex.IsMatch(checksum, @"\A[0-9a-fA-F]{40}\z")) throw new InvalidDataException("无法读取安装器 SHA-1 校验值。");
            if (File.Exists(path))
            {
                await using var existing = File.OpenRead(path);
                if (Convert.ToHexString(await SHA1.HashDataAsync(existing)).Equals(checksum, StringComparison.OrdinalIgnoreCase)) return path;
                throw new IOException("已有安装器文件校验失败，请手动处理：" + path);
            }
            using var response = await Http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead);
            response.EnsureSuccessStatusCode();
            await using (var source = await response.Content.ReadAsStreamAsync())
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
                await source.CopyToAsync(output);
            await using (var stream = File.OpenRead(temporary))
            {
                string hash = Convert.ToHexString(await SHA1.HashDataAsync(stream));
                if (!hash.Equals(checksum, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("安装器文件校验失败。");
            }
            File.Move(temporary, path);
            return path;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
