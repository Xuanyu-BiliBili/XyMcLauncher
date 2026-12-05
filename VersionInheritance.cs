using System;
using System.IO;
using System.Text.Json.Nodes;

namespace XyMcLauncher;

internal static class VersionInheritance
{
    public static (JsonObject Version, string ClientVersion) Resolve(string root, string id)
    {
        var visiting = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return ResolveCore(root, id, visiting);
    }

    private static (JsonObject Version, string ClientVersion) ResolveCore(string root, string id, System.Collections.Generic.HashSet<string> visiting)
    {
        if (string.IsNullOrWhiteSpace(id) || id is "." or ".." || id.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || id.Contains('/') || id.Contains('\\'))
            throw new InvalidDataException("游戏版本名称无效。");
        if (!visiting.Add(id)) throw new InvalidDataException("游戏版本继承关系存在循环。");
        try
        {
            string path = Path.Combine(root, "versions", id, id + ".json");
            var child = JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? throw new InvalidDataException("游戏版本配置无效。");
            string? parentId = child["inheritsFrom"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(parentId)) return (child, id);
            var (parent, clientVersion) = ResolveCore(root, parentId, visiting);
            Merge(parent, child);
            parent.Remove("inheritsFrom");
            return (parent, clientVersion);
        }
        finally { visiting.Remove(id); }
    }

    private static void Merge(JsonObject target, JsonObject source)
    {
        foreach (var property in source)
        {
            if (property.Key == "inheritsFrom") continue;
            if (property.Key == "libraries" && property.Value is JsonArray childLibraries)
            {
                var combined = new JsonArray();
                var seen = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var library in childLibraries) combined.Add(library?.DeepClone());
                foreach (var library in childLibraries)
                {
                    string? key = LibraryKey(library);
                    if (key != null) seen.Add(key);
                }
                if (target["libraries"] is JsonArray parentLibraries)
                    foreach (var library in parentLibraries)
                    {
                        string? key = LibraryKey(library);
                        if (key == null || !seen.Contains(key)) combined.Add(library?.DeepClone());
                    }
                target["libraries"] = combined;
            }
            else if (property.Key == "arguments" && property.Value is JsonObject childArgs)
            {
                var combined = target["arguments"]?.DeepClone() as JsonObject ?? new JsonObject();
                foreach (var arg in childArgs)
                {
                    if (arg.Value is JsonArray childArray)
                    {
                        var array = combined[arg.Key]?.DeepClone() as JsonArray ?? new JsonArray();
                        foreach (var entry in childArray) array.Add(entry?.DeepClone());
                        combined[arg.Key] = array;
                    }
                    else combined[arg.Key] = arg.Value?.DeepClone();
                }
                target["arguments"] = combined;
            }
            else target[property.Key] = property.Value?.DeepClone();
        }
    }

    private static string? LibraryKey(JsonNode? library)
    {
        string? name = library?["name"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(name)) return null;
        string[] parts = name.Split(':');
        if (parts.Length < 3) return name;
        return parts[0] + ":" + parts[1] + (parts.Length > 3 ? ":" + parts[3] : "");
    }
}
