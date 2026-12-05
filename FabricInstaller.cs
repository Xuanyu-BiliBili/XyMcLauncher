using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace XyMcLauncher;

internal static class FabricInstaller
{
    private static readonly HttpClient Http = new(new DownloadSourceHandler()) { Timeout = TimeSpan.FromMinutes(2) };

    public static async Task<string> InstallAsync(string root, string minecraft, string loader, bool mirror, IProgress<string> progress)
    {
        if (!Regex.IsMatch(minecraft, @"\A[A-Za-z0-9._-]+\z") || !Regex.IsMatch(loader, @"\A[0-9A-Za-z._-]+\z"))
            throw new InvalidDataException("游戏或加载器版本无效。");
        string baseJson = Path.Combine(root, "versions", minecraft, minecraft + ".json");
        string baseJar = Path.Combine(root, "versions", minecraft, minecraft + ".jar");
        if (!File.Exists(baseJson) || !File.Exists(baseJar))
            throw new InvalidOperationException("请先从下载页安装对应的原版游戏。");
        string prefix = mirror ? "https://bmclapi2.bangbang93.com/fabric-meta" : "https://meta.fabricmc.net";
        progress.Report("正在获取 Fabric 配置…");
        string profileText = await Http.GetStringAsync(prefix + "/v2/versions/loader/" + Uri.EscapeDataString(minecraft) + "/" + Uri.EscapeDataString(loader) + "/profile/json");
        using var doc = JsonDocument.Parse(profileText);
        var profile = doc.RootElement;
        string id = profile.GetProperty("id").GetString() ?? throw new InvalidDataException("缺少 Fabric 版本名称。");
        if (!Regex.IsMatch(id, @"\A[A-Za-z0-9._-]+\z") || profile.GetProperty("inheritsFrom").GetString() != minecraft)
            throw new InvalidDataException("Fabric 配置与所选游戏版本不匹配。");
        string dest = Path.Combine(root, "versions", id, id + ".json");
        bool alreadyInstalled = File.Exists(dest);
        if (alreadyInstalled)
        {
            var existing = System.Text.Json.Nodes.JsonNode.Parse(await File.ReadAllTextAsync(dest));
            var requested = System.Text.Json.Nodes.JsonNode.Parse(profileText);
            if (!System.Text.Json.Nodes.JsonNode.DeepEquals(existing, requested))
                throw new IOException("该 Fabric 版本的现有配置不同，未覆盖已有配置。");
        }

        foreach (var lib in profile.GetProperty("libraries").EnumerateArray())
        {
            string name = lib.GetProperty("name").GetString() ?? "";
            string[] coords = name.Split(':');
            if (coords.Length != 3 || coords.Any(c => !Regex.IsMatch(c, @"\A[A-Za-z0-9_.+-]+\z")))
                throw new InvalidDataException("不支持的 Fabric 依赖：" + name);
            string relative = coords[0].Replace('.', '/') + "/" + coords[1] + "/" + coords[2] + "/" + coords[1] + "-" + coords[2] + ".jar";
            string repository = lib.GetProperty("url").GetString() ?? "";
            var repo = new Uri(repository);
            if (repo.Scheme != "https" || repo.Host != "maven.fabricmc.net")
                throw new InvalidDataException("不支持的 Fabric 依赖仓库。");
            string url = (mirror ? "https://bmclapi2.bangbang93.com/maven/" : "https://maven.fabricmc.net/") + relative;
            string target = Path.Combine(root, "libraries", relative.Replace('/', Path.DirectorySeparatorChar));
            progress.Report("正在校验依赖：" + coords[1]);
            string sha = lib.TryGetProperty("sha1", out var shaProperty) && shaProperty.ValueKind == JsonValueKind.String
                ? shaProperty.GetString() ?? ""
                : (await Http.GetStringAsync(url + ".sha1")).Trim().Split(' ', '\r', '\n')[0];
            if (!Regex.IsMatch(sha, @"\A[0-9a-fA-F]{40}\z")) throw new InvalidDataException("依赖校验值无效：" + name);
            if (File.Exists(target) && await MatchesAsync(target, sha)) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            string temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
                response.EnsureSuccessStatusCode();
                await using (var input = await response.Content.ReadAsStreamAsync())
                await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write))
                    await input.CopyToAsync(output);
                if (!await MatchesAsync(temp, sha)) throw new InvalidDataException("依赖校验失败：" + name);
                File.Move(temp, target, true);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        if (!alreadyInstalled)
        {
            using var output = new FileStream(dest, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await using var writer = new StreamWriter(output, new System.Text.UTF8Encoding(false));
            await writer.WriteAsync(profileText);
        }
        return id;
    }

    private static async Task<bool> MatchesAsync(string path, string sha)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexString(await SHA1.HashDataAsync(stream)).Equals(sha, StringComparison.OrdinalIgnoreCase);
    }
}
