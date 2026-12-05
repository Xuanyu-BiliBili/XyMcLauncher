using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Windows.Security.Credentials;

namespace XyMcLauncher;

internal sealed record MinecraftSession(string Name, string Id, string AccessToken);
internal sealed record DeviceLogin(string Code, string VerificationUri, string DeviceCode, int Interval, int ExpiresIn);

internal static class MicrosoftLogin
{
    private const string ClientId = "eda0d1a3-61ac-4108-aa5e-ccb64e4eede3";
    private const string Scope = "XboxLive.signin offline_access";
    private const string VaultResource = "XyMcLauncher.Microsoft";
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };
    private static readonly JsonSerializerOptions XboxJson = new() { PropertyNamingPolicy = null };

    public static bool HasSavedAccount()
    {
        try { return new PasswordVault().FindAllByResource(VaultResource).Count > 0; }
        catch (Exception) { return false; }
    }

    public static void Forget()
    {
        var vault = new PasswordVault();
        try { foreach (var credential in vault.FindAllByResource(VaultResource)) vault.Remove(credential); }
        catch (Exception) { }
    }

    public static async Task<DeviceLogin> RequestDeviceCodeAsync(CancellationToken token)
    {
        using var response = await Http.PostAsync("https://login.microsoftonline.com/consumers/oauth2/v2.0/devicecode",
            new FormUrlEncodedContent(new Dictionary<string, string> { ["client_id"] = ClientId, ["scope"] = Scope }), token);
        using var body = await ReadAsync(response, "获取登录验证码", token);
        return new DeviceLogin(Text(body.RootElement, "user_code"), Text(body.RootElement, "verification_uri"),
            Text(body.RootElement, "device_code"), body.RootElement.GetProperty("interval").GetInt32(), body.RootElement.GetProperty("expires_in").GetInt32());
    }

    public static async Task<MinecraftSession> CompleteDeviceLoginAsync(DeviceLogin code, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(code.ExpiresIn));
        int interval = code.Interval;
        while (true)
        {
            await Task.Delay(TimeSpan.FromSeconds(interval), timeout.Token);
            using var response = await Http.PostAsync("https://login.microsoftonline.com/consumers/oauth2/v2.0/token",
                new FormUrlEncodedContent(new Dictionary<string, string> { ["client_id"] = ClientId, ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code", ["device_code"] = code.DeviceCode }), timeout.Token);
            using var result = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
            if (response.IsSuccessStatusCode) return await ExchangeAsync(result.RootElement, timeout.Token);
            string error = result.RootElement.TryGetProperty("error", out var value) ? value.GetString() ?? "" : "";
            if (error == "authorization_pending") continue;
            if (error == "slow_down") { interval += 5; continue; }
            throw new InvalidOperationException("微软登录未完成：" + error);
        }
    }

    public static async Task<MinecraftSession> RefreshAsync(CancellationToken token)
    {
        PasswordCredential credential;
        try { credential = new PasswordVault().FindAllByResource(VaultResource)[0]; credential.RetrievePassword(); }
        catch (Exception) { throw new InvalidOperationException("请先登录微软账户。"); }
        using var response = await Http.PostAsync("https://login.microsoftonline.com/consumers/oauth2/v2.0/token",
            new FormUrlEncodedContent(new Dictionary<string, string> { ["client_id"] = ClientId, ["grant_type"] = "refresh_token", ["refresh_token"] = credential.Password, ["scope"] = Scope }), token);
        using var result = await ReadAsync(response, "刷新微软登录，请重新登录", token);
        return await ExchangeAsync(result.RootElement, token);
    }

    private static async Task<MinecraftSession> ExchangeAsync(JsonElement microsoft, CancellationToken token)
    {
        string msa = Text(microsoft, "access_token");
        string refresh = Text(microsoft, "refresh_token");
        new PasswordVault().Add(new PasswordCredential(VaultResource, "account", refresh));
        using var xblResponse = await Http.PostAsJsonAsync("https://user.auth.xboxlive.com/user/authenticate",
            new { Properties = new { AuthMethod = "RPS", SiteName = "user.auth.xboxlive.com", RpsTicket = "d=" + msa }, RelyingParty = "http://auth.xboxlive.com", TokenType = "JWT" }, XboxJson, token);
        using var xbl = await ReadAsync(xblResponse, "Xbox Live 登录", token);
        using var xstsResponse = await Http.PostAsJsonAsync("https://xsts.auth.xboxlive.com/xsts/authorize",
            new { Properties = new { SandboxId = "RETAIL", UserTokens = new[] { Text(xbl.RootElement, "Token") } }, RelyingParty = "rp://api.minecraftservices.com/", TokenType = "JWT" }, XboxJson, token);
        using var xsts = await ReadAsync(xstsResponse, "Xbox 授权（请检查 Xbox 档案、地区或家庭设置）", token);
        string hash = Text(xsts.RootElement.GetProperty("DisplayClaims").GetProperty("xui")[0], "uhs");
        using var minecraftResponse = await Http.PostAsJsonAsync("https://api.minecraftservices.com/authentication/login_with_xbox",
            new { identityToken = "XBL3.0 x=" + hash + ";" + Text(xsts.RootElement, "Token") }, token);
        using var minecraft = await ReadAsync(minecraftResponse, "Minecraft 登录（请检查应用授权）", token);
        string access = Text(minecraft.RootElement, "access_token");
        using var entitlementRequest = new HttpRequestMessage(HttpMethod.Get, "https://api.minecraftservices.com/entitlements/mcstore");
        entitlementRequest.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", access);
        using var entitlementResponse = await Http.SendAsync(entitlementRequest, token);
        using var entitlement = await ReadAsync(entitlementResponse, "检查游戏使用资格", token);
        bool ownsGame = false;
        foreach (var item in entitlement.RootElement.GetProperty("items").EnumerateArray())
        {
            string entitlementName = Text(item, "name");
            if (entitlementName is "game_minecraft" or "product_minecraft") ownsGame = true;
        }
        if (!ownsGame) throw new InvalidOperationException("该账户没有可用的 Minecraft Java 版使用资格。");
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.minecraftservices.com/minecraft/profile");
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", access);
        using var profileResponse = await Http.SendAsync(request, token);
        using var profile = await ReadAsync(profileResponse, "获取 Minecraft 玩家资料，请确认账户拥有 Java 版并已创建档案", token);
        string id = Text(profile.RootElement, "id");
        string name = Text(profile.RootElement, "name");
        if (id.Length != 32 || !Guid.TryParseExact(id, "N", out _)) throw new InvalidOperationException("Minecraft 玩家 UUID 无效。");
        return new MinecraftSession(name, id, access);
    }

    private static string Text(JsonElement value, string key) => value.GetProperty(key).GetString() ?? throw new InvalidOperationException("登录响应缺少必要信息。");
    private static async Task<JsonDocument> ReadAsync(HttpResponseMessage response, string stage, CancellationToken token)
    {
        if (!response.IsSuccessStatusCode)
        {
            string detail = "";
            try
            {
                using var error = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
                if (error.RootElement.TryGetProperty("XErr", out var code) && code.TryGetInt64(out long number))
                    detail = $"，Xbox 错误代码 {number}";
            }
            catch (JsonException) { }
            throw new InvalidOperationException($"{stage}失败（HTTP {(int)response.StatusCode}{detail}）。");
        }
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
    }
}
