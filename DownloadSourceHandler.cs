using System;
using System.Collections.Concurrent;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace XyMcLauncher;

internal sealed class DownloadSourceHandler : DelegatingHandler
{
    internal static int Mode { get; set; } = 2;
    private static readonly ConcurrentDictionary<string, (bool Mirror, DateTime Expires)> Choices = new();

    public DownloadSourceHandler() : base(new HttpClientHandler()) { }

    internal static Uri? Mirror(Uri uri)
    {
        string? path = uri.Host switch
        {
            "piston-meta.mojang.com" or "launchermeta.mojang.com" or "piston-data.mojang.com" or "launcher.mojang.com" => uri.AbsolutePath,
            "libraries.minecraft.net" or "maven.fabricmc.net" or "maven.minecraftforge.net" => "/maven" + uri.AbsolutePath,
            "maven.neoforged.net" when uri.AbsolutePath.StartsWith("/releases/") => "/maven/" + uri.AbsolutePath[10..],
            "meta.fabricmc.net" => "/fabric-meta" + uri.AbsolutePath,
            "resources.download.minecraft.net" => "/assets" + uri.AbsolutePath,
            _ => null
        };
        return path == null ? null : new Uri("https://bmclapi2.bangbang93.com" + path + uri.Query);
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        Uri? original = request.RequestUri;
        Uri? mirror = original == null ? null : Mirror(original);
        if (Mode != 2 || mirror == null || request.Method != HttpMethod.Get || original == null)
            return await base.SendAsync(request, token);

        bool preferMirror = false;
        if (Choices.TryGetValue(original.Host, out var cached) && cached.Expires > DateTime.UtcNow)
            preferMirror = cached.Mirror;
        else
        {
            using var race = CancellationTokenSource.CreateLinkedTokenSource(token);
            var officialProbe = ProbeAsync(original, race.Token);
            var mirrorProbe = ProbeAsync(mirror, race.Token);
            var first = await Task.WhenAny(officialProbe, mirrorProbe);
            bool success = await first;
            if (!success)
            {
                var second = first == officialProbe ? mirrorProbe : officialProbe;
                if (await second) preferMirror = second == mirrorProbe;
            }
            else preferMirror = first == mirrorProbe;
            race.Cancel();
            Choices[original.Host] = (preferMirror, DateTime.UtcNow.AddMinutes(5));
        }
        Uri firstUrl = preferMirror ? mirror : original;
        Uri secondUrl = preferMirror ? original : mirror;
        try
        {
            var result = await AttemptAsync(request, firstUrl, token);
            if (result.IsSuccessStatusCode) return result;
            result.Dispose();
        }
        catch (Exception ex) when (ex is HttpRequestException || ex is OperationCanceledException && !token.IsCancellationRequested) { }
        token.ThrowIfCancellationRequested();
        Choices.TryRemove(original.Host, out _);
        return await AttemptAsync(request, secondUrl, token);
    }

    private async Task<bool> ProbeAsync(Uri uri, CancellationToken token)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 0);
            using var response = await base.SendAsync(request, timeout.Token);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException) { return false; }
    }

    private async Task<HttpResponseMessage> AttemptAsync(HttpRequestMessage source, Uri uri, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        using var copy = new HttpRequestMessage(source.Method, uri);
        foreach (var header in source.Headers) copy.Headers.TryAddWithoutValidation(header.Key, header.Value);
        return await base.SendAsync(copy, timeout.Token);
    }
}
