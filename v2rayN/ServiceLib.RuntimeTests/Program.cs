using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using ServiceLib.Handler.Builder;
using ServiceLib.Handler.Fmt;
using ReactiveUI.Primitives;
using ServiceLib;
using ServiceLib.Common;
using ServiceLib.Enums;
using ServiceLib.Events;
using ServiceLib.Handler;
using ServiceLib.Helper;
using ServiceLib.Manager;
using ServiceLib.Models.CoreConfigs;
using ServiceLib.Models.Dto;
using ServiceLib.Services;
using ServiceLib.Models.Entities;

// This executable owns a separate portable data directory and uses synthetic nodes only.
// Its upstream SOCKS server answers locally, so no subscription or Internet access is needed.
Environment.SetEnvironmentVariable(Global.LocalAppData, null, EnvironmentVariableTarget.Process);
Directory.SetCurrentDirectory(AppContext.BaseDirectory);
Require(AppManager.Instance.InitApp(), "Initialize isolated application state");
var config = AppManager.Instance.Config;
await CertPemManager.Instance.Init(config);
Require(!config.Inbound[0].EnableMainInbound && config.Inbound[0].LocalPort == 20808,
    "Main local 20808 is disabled by default");
Require(!config.TunModeItem.EnableTun && config.UiItem.CurrentLanguage == "en",
    "TUN defaults off and the interface language is English");
Console.WriteLine($"Runtime checks for New Eridu Proxy {Utils.GetVersionInfo()}");
Require(Global.CoreUrls[ECoreType.v2rayN] == "touka2014/NewEriduProxy", "Keep the fork update feed");

await SQLiteHelper.Instance.DeleteAllAsync<ProfileItem>();
await SQLiteHelper.Instance.DeleteAllAsync<ProfileExItem>();
await SQLiteHelper.Instance.DeleteAllAsync<ServerStatItem>();
await SQLiteHelper.Instance.DeleteAllAsync<RoutingItem>();
var routing = new RoutingItem { Id = "smoke-route", Remarks = "Local smoke test", RuleSet = "[]", DomainStrategy = Global.AsIs };
await SQLiteHelper.Instance.InsertAsync(routing);
config.RoutingBasicItem.RoutingIndexId = routing.Id;
config.GuiItem.EnableStatistics = false;
config.GuiItem.DisplayRealTimeSpeed = false;
config.Inbound[0].NewPort4LAN = true;

await using var upstream = new LocalSocksServer();
var nodes = Enumerable.Range(0, 4).Select(i => new ProfileItem
{
    IndexId = $"smoke-{i}",
    Remarks = $"Local smoke node {i}",
    ConfigType = EConfigType.SOCKS,
    CoreType = i < 2 ? ECoreType.Xray : ECoreType.sing_box,
    Address = "127.0.0.1",
    Port = upstream.Port,
    Network = "raw",
    StreamSecurity = string.Empty,
    Subid = string.Empty,
    Username = string.Empty,
    Password = string.Empty,
}).ToArray();
await SQLiteHelper.Instance.InsertAllAsync(nodes);
await SQLiteHelper.Instance.InsertAsync(new ServerStatItem
{
    IndexId = nodes[3].IndexId, DateNow = DateTime.Now.Date.AddDays(-1).Ticks,
    TodayUp = 1234, TodayDown = 5678, TotalUp = 1234, TotalDown = 5678,
});
await ProfileExManager.Instance.Init();
var parallelSamples = new ConcurrentDictionary<string, bool>();
await StatisticsManager.Instance.Init(config, sample =>
{
    parallelSamples[sample.IndexId] = sample.IsParallel;
    return Task.CompletedTask;
});
Require(StatisticsManager.Instance.ServerStat.Single().TodayDown == 0, "Reset yesterday's daily counters");
await CoreManager.Instance.Init(config, (_, message) => { Console.WriteLine(message); return Task.CompletedTask; });
var telemetry = new ConcurrentDictionary<string, (long Up, long Down)>();
var lastStatus = new ConcurrentDictionary<string, ParallelNodeStatusItem>();
var telemetryTicks = new ConcurrentDictionary<string, int>();
using var subscription = AppEvents.ParallelNodeStatusChanged.AsObservable().Subscribe(update =>
{
    lastStatus[update.IndexId] = update;
    telemetryTicks.AddOrUpdate(update.IndexId, 1, (_, count) => count + 1);
    telemetry.AddOrUpdate(update.IndexId, (update.UploadSpeed, update.DownloadSpeed),
        (_, previous) => (Math.Max(previous.Up, update.UploadSpeed), Math.Max(previous.Down, update.DownloadSpeed)));
});
var mainPortWasListening = IsListening(20808);
var assignments = ProfileExManager.Instance.OrganizeMixedPorts(nodes.Select(node => node.IndexId));
var ports = assignments.Values.Order().ToArray();
Require(ports.SequenceEqual(Enumerable.Range(ports[0], 4)), "Organize four consecutive mixed ports");
Require(ports.All(port => port >= 40000 && port <= 48999), "Stay within the preferred mixed port range");

try
{
    await CheckMainRoutes();
    for (var i = 0; i < nodes.Length; i++)
    {
        var result = await ParallelNodeManager.Instance.StartAsync(nodes[i], assignments[nodes[i].IndexId], i % 2 == 1);
        Require(result.Success, $"Start {nodes[i].CoreType} node {i}: {result.Msg}");
    }
    await WaitUntil(() => nodes.All(node => IsListening(assignments[node.IndexId])), "All four mixed listeners are online");
    var listeners = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners();
    for (var i = 0; i < nodes.Length; i++)
    {
        var expectedAddress = i % 2 == 1 ? IPAddress.Any : IPAddress.Loopback;
        Require(listeners.Any(endpoint => endpoint.Port == assignments[nodes[i].IndexId]
            && (endpoint.Address.Equals(expectedAddress) || (i % 2 == 1 && endpoint.Address.Equals(IPAddress.IPv6Any)))),
            $"Per-node LAN binding for {nodes[i].IndexId}");
    }
    var sameNode = await ParallelNodeManager.Instance.StartAsync(nodes[0], assignments[nodes[0].IndexId], false);
    Require(sameNode.Success, "Starting the same listener again is idempotent");
    var conflictNode = nodes[0].WithIndex("smoke-conflict");
    await SQLiteHelper.Instance.InsertAsync(conflictNode);
    var conflict = await ParallelNodeManager.Instance.StartAsync(conflictNode, assignments[nodes[0].IndexId], false);
    Require(!conflict.Success, "Reject an occupied TCP mixed port");
    using (var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
    {
        conflict = await ParallelNodeManager.Instance.StartAsync(conflictNode, ((IPEndPoint)udp.Client.LocalEndPoint!).Port, false);
        Require(!conflict.Success, "Reject an occupied UDP mixed port");
    }
    await WaitUntil(() => nodes.All(node => telemetryTicks.GetValueOrDefault(node.IndexId) >= 2),
        "Connect every statistics endpoint before transferring data");
    foreach (var node in nodes)
    {
        using var handler = new HttpClientHandler
        {
            Proxy = new WebProxy($"http://127.0.0.1:{assignments[node.IndexId]}"),
            UseProxy = true,
        };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
        using var response = await client.PostAsync("http://198.18.0.1/smoke", new ByteArrayContent(new byte[128 * 1024]));
        response.EnsureSuccessStatusCode();
        Require((await response.Content.ReadAsByteArrayAsync()).Length == LocalSocksServer.PayloadSize,
            $"Transfer upload and download through {node.IndexId}");
    }
    await WaitUntil(() => nodes.All(node => telemetry.TryGetValue(node.IndexId, out var rates) && rates.Up > 0 && rates.Down > 0),
        "Receive independent live upload/download telemetry");
    Require(nodes.All(node => parallelSamples.GetValueOrDefault(node.IndexId)), "Mark all parallel accounting samples with their source");
    await StatisticsManager.Instance.SaveTo();
    foreach (var node in nodes)
    {
        var stat = await SQLiteHelper.Instance.TableAsync<ServerStatItem>().FirstOrDefaultAsync(item => item.IndexId == node.IndexId);
        Require(stat is { TodayUp: > 0, TodayDown: > 0, TotalUp: > 0, TotalDown: > 0 }, $"Persist daily/lifetime statistics for {node.IndexId}");
    }
    Require(IsListening(20808) == mainPortWasListening && !config.Inbound[0].EnableMainInbound && !config.TunModeItem.EnableTun,
        "Parallel listeners do not enable the main inbound or TUN");
    await ParallelNodeManager.Instance.StopAsync(nodes[0].IndexId);
    Require(!IsListening(assignments[nodes[0].IndexId]) && nodes.Skip(1).All(node => ParallelNodeManager.Instance.IsRunning(node.IndexId)),
        "Stop one selected node without stopping the others");
    await ProfileExManager.Instance.SaveTo();
    for (var i = 0; i < nodes.Length; i++)
    {
        var indexId = nodes[i].IndexId;
        var profile = await SQLiteHelper.Instance.TableAsync<ProfileExItem>().FirstOrDefaultAsync(item => item.IndexId == indexId);
        Require(profile is not null && profile.MixedPort == assignments[nodes[i].IndexId] && profile.AllowLan == (i % 2 == 1),
            $"Persist mixed port and LAN policy for {nodes[i].IndexId}");
    }
    var manager = ParallelNodeManager.Instance;
    var replace = nodes[1];
    var port = assignments[replace.IndexId];
    var oldConfigPaths = Directory.GetFiles(Utils.GetBinConfigPath(), "configParallel*.json");
    foreach (var occupied in new[] { assignments[nodes[0].IndexId], upstream.Port })
    {
        var failed = await manager.StartAsync(replace, occupied, true);
        Require(!failed.Success && manager.IsRunning(replace.IndexId) && lastStatus[replace.IndexId].IsRunning
            && await ConnectionHandler.WaitForSocksPort(port, retry: false) && oldConfigPaths.All(File.Exists)
            && ProfileExManager.Instance.GetMixedPort(replace.IndexId) == port,
            $"A reserved or occupied replacement port {occupied} leaves the old listener serving");
    }
    using var probe = new TcpListener(IPAddress.Loopback, 0);
    probe.Start();
    var newPort = ((IPEndPoint)probe.LocalEndpoint).Port;
    probe.Stop();
    var template = new FullConfigTemplateItem
    {
        Id = "smoke-template", CoreType = ECoreType.Xray, Enabled = true, Config = """{"inbounds":[]}"""
    };
    await SQLiteHelper.Instance.ReplaceAsync(template);
    try
    {
        var templated = await manager.StartAsync(replace, newPort, true);
        Require(!templated.Success && templated.Msg.Contains("template") && templated.Msg.Contains("Xray")
            && await ConnectionHandler.WaitForSocksPort(port, retry: false) && oldConfigPaths.All(File.Exists),
            "A different-port template conflict identifies the core and preserves the old listener");
        var other = nodes[2].WithIndex("smoke-other-template-core");
        await SQLiteHelper.Instance.InsertAsync(other);
        Require((await manager.StartAsync(other, newPort, false)).Success,
            "An Xray template allows a new sing-box parallel listener");
        await manager.StopAsync(other.IndexId);
        await ConfigHandler.RemoveServers(config, [other]);

        templated = await manager.StartAsync(replace, port, false);
        Require(!templated.Success && !manager.IsRunning(replace.IndexId) && !IsListening(port)
            && !lastStatus[replace.IndexId].IsRunning && lastStatus[replace.IndexId].UploadSpeed == 0
            && oldConfigPaths.Count(File.Exists) == oldConfigPaths.Length - 1
            && ProfileExManager.Instance.GetMixedPort(replace.IndexId) == port,
            "A same-port LAN rebind stops first and preserves the saved port if validation fails");
    }
    finally
    {
        await SQLiteHelper.Instance.DeleteAsync(template);
    }
    Require((await manager.StartAsync(replace, newPort, true)).Success, "Restart after removing the template");
    Require((await manager.StartAsync(replace, port, true)).Success && IsListening(port) && !IsListening(newPort),
        "A successful different-port rebind retires its old listener");

    foreach (var unsupported in new[] { ECoreType.v2fly, ECoreType.v2fly_v5 })
    {
        var candidate = nodes[0].WithIndex($"smoke-{unsupported}");
        candidate.CoreType = unsupported;
        await SQLiteHelper.Instance.InsertAsync(candidate);
        var declined = await manager.StartAsync(candidate, newPort, false);
        Require(!declined.Success && declined.Msg.Contains(unsupported.ToString()) && !IsListening(newPort),
            $"Decline parallel start for {unsupported} with an actionable message");
    }
    Require((await manager.StartAsync(replace, port, false)).Success &&
        IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(e => e.Port == port && e.Address.Equals(IPAddress.Loopback)),
        "A same-port LAN change rebinds the running listener to loopback");
    Require((await manager.RestartIfRunningAsync(replace.IndexId))?.Success == true, "Reapply an edited running profile");
    await Task.Delay(1800);
    Require(manager.IsRunning(replace.IndexId) && IsListening(port) && lastStatus[replace.IndexId].IsRunning,
        "The retired process monitor cannot remove its replacement");

    var coreDir = Utils.GetBinPath("", "Xray");
    var xrayName = Utils.GetExeName("xray");
    var testZip = Utils.GetTempPath("smoke-core.zip");
    using (var archive = new ZipArchive(File.Create(testZip), ZipArchiveMode.Create))
    {
        archive.CreateEntryFromFile(Path.Combine(coreDir, xrayName), xrayName, CompressionLevel.NoCompression);
    }
    await CoreManager.Instance.UpgradeCoresAsync([ECoreType.Xray], async () =>
    {
        Require(!IsListening(port) && nodes.Skip(2).All(node => manager.IsRunning(node.IndexId)),
            "Upgrading Xray stops its listeners and preserves both sing-box listeners");
        await FileUtils.InstallCoreZipAsync(testZip, coreDir, ["xray"]);
    });
    Require((await manager.StartAsync(replace, port, true)).Success, "Launch the replaced Xray executable");
    // Only the freshly replaced Xray in this harness directory is running.
    var ownedExecutable = Path.GetFullPath(Path.Combine(coreDir, xrayName));
    var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    using (var process = System.Diagnostics.Process.GetProcessesByName("xray").Single(p =>
    {
        try { return string.Equals(p.MainModule?.FileName, ownedExecutable, comparison); }
        catch (System.ComponentModel.Win32Exception) { return false; }
        catch (InvalidOperationException) { return false; }
    }))
    {
        process.Kill();
        await process.WaitForExitAsync();
    }
    await WaitUntil(() => lastStatus[replace.IndexId].Message == "Core exited" && !IsListening(port),
        "Unexpected core exit clears the listener status");
    File.Delete(testZip);

    await ConfigHandler.RemoveServers(config, [nodes[2]]);
    Require(!manager.IsRunning(nodes[2].IndexId) && !IsListening(assignments[nodes[2].IndexId])
        && !File.Exists(Utils.GetBinPath($"cache-parallel-{Utils.GetMd5(nodes[2].IndexId)}.db")),
        "Deleting a profile retires its running listener and cache");
    Require(!(await manager.StartAsync(nodes[2], assignments[nodes[2].IndexId], false)).Success,
        "A stale selection cannot relaunch a deleted profile");
    await CheckSubscriptionReplacement();

}
finally
{
    await ParallelNodeManager.Instance.StopAllAsync();
    StatisticsManager.Instance.Close();
    await SQLiteHelper.Instance.DisposeDbConnectionAsync();
}
Require(ports.All(port => !IsListening(port)), "Stop all listeners");
Require(Directory.GetFiles(Utils.GetBinConfigPath(), "configParallel*.json").Length == 0, "Remove temporary parallel configurations");
Console.WriteLine("Runtime smoke checks passed.");

async Task CheckMainRoutes()
{
    var inbound = config.Inbound[0];
    using var probe = new TcpListener(IPAddress.Loopback, 0);
    probe.Start();
    inbound.LocalPort = ((IPEndPoint)probe.LocalEndpoint).Port;
    probe.Stop();
    inbound.AllowLANConn = true;
    inbound.SecondLocalPortEnabled = true;
    var legacy = config.TunModeItem.EnableLegacyProtect;
    var pingUrl = config.SpeedTestItem.SpeedPingTestUrl;
    var ipUrl = config.SpeedTestItem.IPAPIUrl;
    try
    {
        var idle = await CoreConfigContextBuilder.BuildAll(config, nodes[0]);
        Require(MainCoreRoute.FromContexts(idle.MainResult.Context, null) == null,
            "Ordinary main core without public inbound or TUN has no availability probe");
        Require((await ConnectionHandler.RunAvailabilityCheck().WaitAsync(TimeSpan.FromSeconds(1))).Time < 0,
            "An idle availability check returns immediately");
        Require(await DownloadService.CheckProxy(true).WaitAsync(TimeSpan.FromSeconds(1)) == null,
            "A disabled main listener without a hop skips the download proxy wait");
        config.TunModeItem.EnableTun = true;
        config.TunModeItem.EnableLegacyProtect = false;
        foreach (var node in new[] { nodes[0], nodes[2] })
        {
            var native = await CoreConfigContextBuilder.BuildAll(config, node);
            var context = native.MainResult.Context;
            var route = MainCoreRoute.FromContexts(context, native.PreSocksResult?.Context);
            Require(native.Success && native.PreSocksResult == null && context.IsTunEnabled && route is { SocksPort: null } && route.ProfileId == node.IndexId,
                $"{node.CoreType} native TUN selects OS routing for availability with the public port off");
            var output = await CoreConfigHandler.GenerateClientConfig(context, null);
            var inbounds = JsonNode.Parse(output.Data!.ToString()!)!["inbounds"]!.AsArray();
            Require(inbounds.Any(x => (string?)(x?["protocol"] ?? x?["type"]) == "tun") &&
                !inbounds.Any(x => (int?)(x?["port"] ?? x?["listen_port"]) == inbound.LocalPort),
                $"{node.CoreType} generates a TUN inbound without a local mixed port");
        }
        await CheckOsRouteHttp();
        config.TunModeItem.EnableLegacyProtect = true;
        var contexts = await CoreConfigContextBuilder.BuildAll(config, nodes[0]);
        var main = contexts.MainResult.Context;
        var front = contexts.PreSocksResult?.Context;
        Require(contexts.Success && main.RequireLoopbackInbound && front?.IsTunEnabled == true
            && front.Node.Port == inbound.LocalPort, "Legacy TUN connects to the configured Xray hop");
        var generated = await CoreConfigHandler.GenerateClientConfig(main, null);
        var only = JsonNode.Parse(generated.Data!.ToString()!)!["inbounds"]!.AsArray().Single()!;
        Require(only["listen"]!.ToString() == Global.Loopback && (int)only["port"]! == inbound.LocalPort
            && !inbound.EnableMainInbound, "The internal hop opens only loopback with the public switch off");
        // Launch just the generated main context. The harness never installs a TUN device or changes host routes.
        await CoreManager.Instance.LoadCore(main, null);
        using var client = new TcpClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await client.ConnectAsync(IPAddress.Loopback, inbound.LocalPort, timeout.Token);
        await client.GetStream().WriteAsync(new byte[] { 5, 1, 0 }, timeout.Token);
        var reply = new byte[2];
        await client.GetStream().ReadExactlyAsync(reply, timeout.Token);
        Require(reply.SequenceEqual(new byte[] { 5, 0 }), "Real Xray accepts the TUN front end's SOCKS greeting");
        Require(CoreManager.Instance.ActiveRoute?.SocksPort == inbound.LocalPort
            && (await DownloadService.CheckProxy(true))?.Address?.Port == inbound.LocalPort,
            "The availability and download checks select the live private legacy hop");
        Require(Enumerable.Range(inbound.LocalPort, 3).All(p => ProfileExManager.Instance.IsReservedMixedPort("probe", p)),
            "Configured main, secondary and LAN ports are reserved even when disabled");
    }
    finally
    {
        await CoreManager.Instance.CoreStop();
        inbound.LocalPort = Global.DefaultLocalPort;
        inbound.AllowLANConn = false;
        inbound.SecondLocalPortEnabled = false;
        config.TunModeItem.EnableTun = false;
        config.TunModeItem.EnableLegacyProtect = legacy;
        config.SpeedTestItem.SpeedPingTestUrl = pingUrl;
        config.SpeedTestItem.IPAPIUrl = ipUrl;
    }
}

async Task CheckOsRouteHttp()
{
    using var server = new TcpListener(IPAddress.Loopback, 0);
    server.Start();
    var port = ((IPEndPoint)server.LocalEndpoint).Port;
    config.SpeedTestItem.SpeedPingTestUrl = $"http://127.0.0.1:{port}/ping";
    config.SpeedTestItem.IPAPIUrl = $"http://127.0.0.1:{port}/ip";
    var check = ConnectionHandler.RunAvailabilityCheck(new MainCoreRoute(nodes[0].IndexId, null));
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
    foreach (var path in new[] { "/ping", "/ping", "/ip" })
    {
        using var client = await server.AcceptTcpClientAsync(timeout.Token);
        var stream = client.GetStream();
        using var reader = new StreamReader(stream, leaveOpen: true);
        var request = await reader.ReadLineAsync(timeout.Token);
        Require(request?.Split(' ')[1] == path, $"OS-routed availability requests {path}");
        while (await reader.ReadLineAsync(timeout.Token) is { Length: > 0 }) { }
        await Task.Delay(15, timeout.Token);
        var body = path == "/ip" ? """{"ip":"192.0.2.42","country_code":"SG"}""" : "ok";
        var headers = $"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(headers + body), timeout.Token);
    }
    var result = await check.WaitAsync(timeout.Token);
    Require(result.Time > 0 && result.Ip.Contains("192.0.2.42"), "Both latency and exit IP use the OS route");
}

async Task CheckSubscriptionReplacement()
{
    const string subId = "smoke-subscription";
    var uri = $"socks://127.0.0.1:{upstream.Port}#Subscription";
    var manager = ParallelNodeManager.Instance;
    var settings = ProfileExManager.Instance;
    Require(await ConfigHandler.AddBatchServers(config, uri, subId, true) == 1, "Import a synthetic subscription");
    var old = (await AppManager.Instance.ProfileItems(subId))!.Single();
    var port = settings.GetMixedPort(old.IndexId);
    Require((await manager.StartAsync(old, port, true)).Success, "Start the subscription's LAN listener");
    Require(await ConfigHandler.AddBatchServers(config, "not a profile", subId, true) < 1 && manager.IsRunning(old.IndexId),
        "A failed refresh keeps the original listener");
    Require(await ConfigHandler.AddBatchServers(config, uri, subId, true) == 1, "Refresh the same subscription");
    var next = (await AppManager.Instance.ProfileItems(subId))!.Single();
    var saved = await SQLiteHelper.Instance.TableAsync<ProfileExItem>().FirstAsync(item => item.IndexId == next.IndexId);
    Require(old.IndexId != next.IndexId && saved.MixedPort == port && saved.AllowLan && !IsListening(port)
        && !(await settings.GetProfileExs()).Any(item => item.IndexId == old.IndexId)
        && await SQLiteHelper.Instance.TableAsync<ProfileExItem>().Where(item => item.IndexId == old.IndexId).CountAsync() == 0,
        "Refresh transfers a unique listener assignment and removes the old runtime and settings");
    Require(await ConfigHandler.AddBatchServers(config, uri + Environment.NewLine + uri.Replace("#Subscription", "#%53ubscription"), subId, true) == 2,
        "Refresh a subscription with duplicate candidates");
    var duplicates = (await AppManager.Instance.ProfileItems(subId))!;
    Require(duplicates.All(item => !settings.GetAllowLan(item.IndexId)) &&
        duplicates.Select(item => settings.GetMixedPort(item.IndexId)).Distinct().Count() == 2,
        "Ambiguous replacements get distinct ports and loopback bindings");

    var masque = new ProfileItem { ConfigType = EConfigType.MASQUE, Address = "127.0.0.1", Port = 443, Password = "synthetic", Remarks = "Inner import" };
    var inner = InnerFmt.ToUri([masque])!;
    Require(await ConfigHandler.AddBatchServers(config, inner, subId, false) == 1, "Import a MASQUE internal URI");
    var manual = (await AppManager.Instance.ProfileItems(subId))!.Single(item => !item.IsSub);
    var assigned = await SQLiteHelper.Instance.TableAsync<ProfileExItem>().FirstAsync(item => item.IndexId == manual.IndexId);
    Require(assigned.MixedPort is >= Global.ParallelPortMin and <= Global.ParallelPortMax, "Internal URI port is saved at import");
    await ConfigHandler.RemoveServersViaSubid(config, subId, true);
    Require((await AppManager.Instance.ProfileItems(subId))!.Single().IndexId == manual.IndexId, "Subscription-only deletion preserves manual profiles");
}

static bool IsListening(int port) => IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(endpoint => endpoint.Port == port);
static void Require(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
    Console.WriteLine($"PASS: {message}");
}
static async Task WaitUntil(Func<bool> condition, string message)
{
    var deadline = DateTime.UtcNow.AddSeconds(15);
    while (!condition() && DateTime.UtcNow < deadline) await Task.Delay(200);
    Require(condition(), message);
}

internal sealed class LocalSocksServer : IAsyncDisposable
{
    public const int PayloadSize = 256 * 1024;
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptTask;
    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public LocalSocksServer()
    {
        _listener.Start();
        _acceptTask = AcceptAsync();
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(_cts.Token);
                _ = HandleAsync(client);
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task HandleAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(15));
                var token = timeout.Token;
                var stream = client.GetStream();
                var greeting = new byte[2];
                await stream.ReadExactlyAsync(greeting, token);
                await stream.ReadExactlyAsync(new byte[greeting[1]], token);
                await stream.WriteAsync(new byte[] { 5, 0 }, token);
                var request = new byte[4];
                await stream.ReadExactlyAsync(request, token);
                var addressLength = request[3] switch
                {
                    1 => 4,
                    4 => 16,
                    3 => await ReadByteAsync(stream, token),
                    _ => throw new IOException("Invalid SOCKS address type"),
                };
                await stream.ReadExactlyAsync(new byte[addressLength + 2], token);
                await stream.WriteAsync(new byte[] { 5, 0, 0, 1, 127, 0, 0, 1, 0, 80 }, token);
                var header = new StringBuilder();
                while (!header.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
                {
                    header.Append((char)await ReadByteAsync(stream, token));
                    if (header.Length > 16384) throw new IOException("HTTP header is too large");
                }
                var lengthLine = header.ToString().Split("\r\n").FirstOrDefault(line => line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase));
                var length = lengthLine is null ? 0 : int.Parse(lengthLine.Split(':', 2)[1].Trim());
                await stream.ReadExactlyAsync(new byte[length], token);
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {PayloadSize}\r\nConnection: close\r\n\r\n"), token);
                await stream.WriteAsync(new byte[PayloadSize], token);
            }
            catch (OperationCanceledException) { }
            catch (IOException) { }
        }
    }

    private static async Task<int> ReadByteAsync(NetworkStream stream, CancellationToken token)
    {
        var buffer = new byte[1];
        await stream.ReadExactlyAsync(buffer, token);
        return buffer[0];
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync();
        _listener.Stop();
        await _acceptTask;
        _cts.Dispose();
    }
}

internal static class ProfileSmokeExtensions
{
    public static ProfileItem WithIndex(this ProfileItem source, string indexId) => new()
    {
        IndexId = indexId, Remarks = "Port conflict probe", ConfigType = source.ConfigType,
        CoreType = source.CoreType, Address = source.Address, Port = source.Port,
        Network = source.Network, StreamSecurity = source.StreamSecurity,
    };
}
