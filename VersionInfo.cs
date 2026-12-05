namespace XyMcLauncher;

public sealed record VersionInfo(string Id, string Type, string Url, string Sha1, string ReleaseTime)
{
    public string Display => $"{Id}  ·  {Type switch { "release" => "正式版", "snapshot" => "快照", "old_beta" => "旧版 Beta", "old_alpha" => "旧版 Alpha", _ => Type }}";
}
