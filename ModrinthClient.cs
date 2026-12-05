using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace XyMcLauncher;

public sealed record ModProject(string Id, string Title, string Description, string Author);
public sealed record ModVersion(string Name, string Filename, string Url, string Sha512, string[] RequiredDependencies)
{
    public override string ToString() => Name;
}

internal static class ModrinthClient
{
    private static readonly HttpClient Http = CreateClient();
    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("XyMcLauncher/0.1.0 (+https://github.com/Xuanyu-BiliBili/XyMcLauncher)");
        return client;
    }

    public static async Task<IReadOnlyList<ModProject>> SearchAsync(string query, string game, string loader)
    {
        var facets = new List<string[]> { new[] { "project_type:mod" }, new[] { "categories:" + loader } };
        if (!string.IsNullOrWhiteSpace(game)) facets.Add(new[] { "versions:" + game });
        string url = "https://api.modrinth.com/v2/search?limit=30&query=" + Uri.EscapeDataString(query)
            + "&facets=" + Uri.EscapeDataString(JsonSerializer.Serialize(facets));
        using var doc = JsonDocument.Parse(await Http.GetStringAsync(url));
        return doc.RootElement.GetProperty("hits").EnumerateArray().Select(item => new ModProject(
            item.GetProperty("project_id").GetString()!, item.GetProperty("title").GetString() ?? "",
            item.GetProperty("description").GetString() ?? "", "作者：" + item.GetProperty("author").GetString())).ToArray();
    }

    public static async Task<IReadOnlyList<ModVersion>> VersionsAsync(string id, string game, string loader)
    {
        string url = "https://api.modrinth.com/v2/project/" + Uri.EscapeDataString(id) + "/version?loaders="
            + Uri.EscapeDataString(JsonSerializer.Serialize(new[] { loader }))
            + "&game_versions=" + Uri.EscapeDataString(JsonSerializer.Serialize(new[] { game }));
        using var doc = JsonDocument.Parse(await Http.GetStringAsync(url));
        var versions = new List<ModVersion>();
        foreach (var version in doc.RootElement.EnumerateArray())
        {
            var files = version.GetProperty("files").EnumerateArray().ToArray();
            if (files.Length == 0) continue;
            var file = files.FirstOrDefault(f => f.TryGetProperty("primary", out var primary) && primary.GetBoolean());
            if (file.ValueKind == JsonValueKind.Undefined) file = files[0];
            if (!file.GetProperty("hashes").TryGetProperty("sha512", out var hash)) continue;
            string[] dependencies = version.GetProperty("dependencies").EnumerateArray()
                .Where(d => d.GetProperty("dependency_type").GetString() == "required")
                .Select(d => d.TryGetProperty("project_id", out var project) && project.ValueKind == JsonValueKind.String ? project.GetString()! :
                    d.TryGetProperty("file_name", out var filename) && filename.ValueKind == JsonValueKind.String ? filename.GetString()! : "未标明")
                .ToArray();
            versions.Add(new ModVersion(version.GetProperty("name").GetString() ?? "未命名版本",
                file.GetProperty("filename").GetString()!, file.GetProperty("url").GetString()!, hash.GetString()!, dependencies));
        }
        return versions;
    }

    public static async Task<string> DownloadAsync(ModVersion version, string directory)
    {
        string name = version.Filename;
        if (name != Path.GetFileName(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            !name.EndsWith(".jar", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("模组文件名无效。");
        var uri = new Uri(version.Url);
        if (uri.Scheme != Uri.UriSchemeHttps || !uri.Host.Equals("cdn.modrinth.com", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("模组下载地址不受支持。");
        string target = Path.Combine(directory, name);
        if (File.Exists(target))
        {
            await using var existing = File.OpenRead(target);
            string existingHash = Convert.ToHexString(await SHA512.HashDataAsync(existing));
            if (existingHash.Equals(version.Sha512, StringComparison.OrdinalIgnoreCase)) return target;
            throw new IOException("目标文件已存在且内容不同，请先处理已有文件。");
        }
        string temp = Path.Combine(directory, "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using var response = await Http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead);
            response.EnsureSuccessStatusCode();
            await using (var input = await response.Content.ReadAsStreamAsync())
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write))
                await input.CopyToAsync(output);
            await using (var stream = File.OpenRead(temp))
            {
                string actual = Convert.ToHexString(await SHA512.HashDataAsync(stream)).ToLowerInvariant();
                if (!actual.Equals(version.Sha512, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("模组文件校验失败。");
            }
            File.Move(temp, target);
            return target;
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
