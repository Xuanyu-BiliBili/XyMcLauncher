using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using XyMcLauncher;

static string Hash(byte[] bytes) => Convert.ToHexString(SHA1.HashData(bytes)).ToLowerInvariant();
static void Check(bool passed, string label) { if (!passed) throw new Exception(label); Console.WriteLine("PASS: " + label); }

var portProbe = new TcpListener(IPAddress.Loopback, 0);
portProbe.Start();
int port = ((IPEndPoint)portProbe.LocalEndpoint).Port;
portProbe.Stop();
string origin = $"http://127.0.0.1:{port}/";
using var listener = new TcpListener(IPAddress.Loopback, port);
listener.Start();
using var serverStop = new CancellationTokenSource();
byte[] client = Encoding.UTF8.GetBytes("test client content");
byte[] assets = Encoding.UTF8.GetBytes("{\"objects\":{}}");
byte[] metadata = JsonSerializer.SerializeToUtf8Bytes(new
{
    downloads = new { client = new { url = origin + "client", sha1 = Hash(client) } },
    assetIndex = new { id = "empty", url = origin + "assets", sha1 = Hash(assets) },
    libraries = Array.Empty<object>()
});
int attempts = 0;
bool corrupt = false;
var server = Task.Run(async () =>
{
    try
    {
        while (!serverStop.IsCancellationRequested)
        {
            using var connection = await listener.AcceptTcpClientAsync(serverStop.Token);
            using var stream = connection.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, true);
            string path = (await reader.ReadLineAsync())!.Split(' ')[1];
            while (!string.IsNullOrEmpty(await reader.ReadLineAsync())) { }
            if (path == "/client" && Interlocked.Increment(ref attempts) == 1)
            {
                await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 503 Unavailable\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"));
                continue;
            }
            byte[] data = path == "/metadata" ? metadata : path == "/assets" ? assets :
                corrupt ? Encoding.UTF8.GetBytes("corrupt") : client;
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {data.Length}\r\nConnection: close\r\n\r\n"));
            await stream.WriteAsync(data);
        }
    }
    catch (OperationCanceledException) { }
});
string root = Path.Combine(Path.GetTempPath(), "XyMcLauncher-check-" + Guid.NewGuid().ToString("N"));
try
{
    var version = new VersionInfo("fixture", "release", origin + "metadata", Hash(metadata), "");
    var progress = new Progress<InstallProgress>();
    await new MinecraftInstaller(root, false).InstallAsync(version, progress);
    Check(attempts == 2, "transient failure retried");
    Check(File.ReadAllBytes(Path.Combine(root, "versions", "fixture", "fixture.jar")).AsSpan().SequenceEqual(client), "verified client committed");
    await new MinecraftInstaller(root, false).InstallAsync(version, progress);
    Check(attempts == 2, "verified file skipped on retry");
    File.Delete(Path.Combine(root, "versions", "fixture", "fixture.jar"));
    corrupt = true;
    bool rejected = false;
    try { await new MinecraftInstaller(root, false).InstallAsync(version, progress); }
    catch (IOException) { rejected = true; }
    Check(rejected && !File.Exists(Path.Combine(root, "versions", "fixture", "fixture.jar")), "corrupt file rejected");
    using var canceled = new CancellationTokenSource();
    canceled.Cancel();
    bool stopped = false;
    try { await new MinecraftInstaller(root, false).InstallAsync(version, progress, canceled.Token); }
    catch (OperationCanceledException) { stopped = true; }
    Check(stopped, "cancellation propagated");
    Check(Directory.GetFiles(root, "*.tmp", SearchOption.AllDirectories).Length == 0, "temporary files cleaned");
    using var rules = JsonDocument.Parse("{\"rules\":[{\"action\":\"allow\",\"os\":{\"name\":\"linux\"}}]}");
    Check(!MinecraftInstaller.AppliesToWindows(rules.RootElement), "non-Windows library excluded");
}
finally
{
    serverStop.Cancel();
    listener.Stop();
    await server;
    Directory.Delete(root, true);
}
