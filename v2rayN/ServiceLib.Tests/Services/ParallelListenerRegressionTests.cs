namespace ServiceLib.Tests.Services;

public class ParallelListenerRegressionTests
{
    [Test]
    [Arguments("")]
    [Arguments("410")]
    public async Task TelemetryPreservesPortEditAndStoppedRowsHaveNoLiveRates(string edit)
    {
        var row = new ProfileItemModel { MixedPort = edit };
        var heartbeat = new ParallelNodeStatusItem { IsRunning = true, MixedPort = 41000, UploadSpeed = 32 };
        row.UpdateParallelStatus(heartbeat);
        row.UpdateTrafficTotals(new ServerSpeedItem { TotalUp = 81, ProxyUp = 99 });
        await row.MixedPort.Should().BeEqualTo(edit);
        await row.UploadSpeed.Should().BeEqualTo($"{Utils.HumanFy(32)}/s");
        await row.TotalUp.Should().BeEqualTo(Utils.HumanFy(81));

        row.UpdateParallelStatus(new ParallelNodeStatusItem { IsRunning = false });
        row.UpdateTrafficTotals(new ServerSpeedItem { TotalUp = 91, ProxyDown = 77 });
        await row.UploadSpeed.Should().BeEqualTo(string.Empty);
        await row.DownloadSpeed.Should().BeEqualTo(string.Empty);
        await row.TotalUp.Should().BeEqualTo(Utils.HumanFy(91));
    }

    [Test]
    public async Task FailedCoreZipPreservesInstalledExecutableAndDownload()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var name = Utils.GetExeName("xray");
            var exe = Path.Combine(directory.FullName, name);
            var archivePath = Path.Combine(directory.FullName, "core.zip");
            await File.WriteAllTextAsync(exe, "previous");
            using (var archive = System.IO.Compression.ZipFile.Open(archivePath, System.IO.Compression.ZipArchiveMode.Create))
            {
                using var writer = new StreamWriter(archive.CreateEntry("wrong-core").Open());
                writer.Write("replacement");
            }

            await Assert.That(() => FileUtils.InstallCoreZipAsync(archivePath, directory.FullName, ["xray"]))
                .Throws<InvalidDataException>();
            await (await File.ReadAllTextAsync(exe)).Should().BeEqualTo("previous");
            await File.Exists(archivePath).Should().BeTrue();
            await directory.GetDirectories().Length.Should().BeEqualTo(0);
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Test]
    [Arguments(0, true)]
    [Arguments(255, false)]
    public async Task SocksReadinessWaitsForASlowFragmentedGreeting(int method, bool ready)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var check = ConnectionHandler.WaitForSocksPort(((IPEndPoint)listener.LocalEndpoint).Port,
            retry: false, cancellationToken: timeout.Token);
        using var client = await listener.AcceptTcpClientAsync(timeout.Token);
        var stream = client.GetStream();
        var greeting = new byte[3];
        await stream.ReadExactlyAsync(greeting, timeout.Token);
        await Task.Delay(100, timeout.Token);
        await stream.WriteAsync(new byte[] { 5 }, timeout.Token);
        await Task.Delay(25, timeout.Token);
        await stream.WriteAsync(new byte[] { (byte)method }, timeout.Token);
        await (await check).Should().BeEqualTo(ready);
    }

    [Test]
    public async Task CoreZipInstallsLastDuplicateAndRetriesTransientAccessDenial()
    {
        var directory = Directory.CreateTempSubdirectory();
        var name = Utils.GetExeName("xray");
        var exe = Path.Combine(directory.FullName, name);
        try
        {
            var archivePath = Path.Combine(directory.FullName, "core.zip");
            await File.WriteAllTextAsync(exe, "previous");
            using (var archive = System.IO.Compression.ZipFile.Open(archivePath, System.IO.Compression.ZipArchiveMode.Create))
            {
                foreach (var folder in new[] { "first", "last" })
                {
                    using var writer = new StreamWriter(archive.CreateEntry($"{folder}/{name}").Open());
                    writer.Write(folder);
                }
            }
            if (OperatingSystem.IsWindows())
            {
                File.SetAttributes(exe, FileAttributes.ReadOnly);
            }
            var install = FileUtils.InstallCoreZipAsync(archivePath, directory.FullName, ["xray"]);
            if (OperatingSystem.IsWindows())
            {
                // The first replace hit the read-only target and yielded for the bounded retry.
                await install.IsCompleted.Should().BeFalse();
                File.SetAttributes(exe, FileAttributes.Normal);
            }
            await install;
            await (await File.ReadAllTextAsync(exe)).Should().BeEqualTo("last");
            await File.Exists(archivePath).Should().BeTrue();
            await directory.GetDirectories().Length.Should().BeEqualTo(0);
            if (OperatingSystem.IsWindows())
            {
                await File.WriteAllTextAsync(exe, "installed");
                File.SetAttributes(exe, FileAttributes.ReadOnly);
                await Assert.That(() => FileUtils.InstallCoreZipAsync(archivePath, directory.FullName, ["xray"])
                    .WaitAsync(TimeSpan.FromSeconds(8))).Throws<UnauthorizedAccessException>();
                await (await File.ReadAllTextAsync(exe)).Should().BeEqualTo("installed");
                await File.Exists(archivePath).Should().BeTrue();
                await directory.GetDirectories().Length.Should().BeEqualTo(0);
            }
        }
        finally
        {
            if (File.Exists(exe))
            {
                File.SetAttributes(exe, FileAttributes.Normal);
            }
            directory.Delete(true);
        }
    }

    [Test]
    public async Task StableUpdateCheckHandlesAPrereleaseOnlyFork()
    {
        using var handler = new ReleaseHandler();
        using var download = new DownloadService { Handler = handler };
        var updates = new UpdateService(download, new Config(), (_, _) => Task.CompletedTask);
        var result = await updates.CheckHasUpdateOnly(ECoreType.v2rayN, false);
        await result.Success.Should().BeFalse();
        await result.Msg.Should().BeEqualTo("No stable release was found.");
        await handler.Url.Should().BeEqualTo("https://github.com/touka2014/NewEriduProxy/releases/latest");
        var preview = await updates.CheckHasUpdateOnly(ECoreType.v2rayN, true);
        await preview.Success.Should().BeTrue();
        await preview.Version!.ToString().Should().BeEqualTo("v99.0.0-beta.3");
        await handler.Url.Should().BeEqualTo("https://api.github.com/repos/touka2014/NewEriduProxy/releases");
        await handler.UserAgent.Should().BeEqualTo(Global.AppName);
    }

    private sealed class ReleaseHandler : HttpMessageHandler
    {
        public string? Url { get; private set; }
        public string? UserAgent { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Url = request.RequestUri?.AbsoluteUri;
            UserAgent = request.Headers.UserAgent.ToString();
            if (request.RequestUri!.AbsolutePath.EndsWith("/latest"))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""[{"tag_name":"v99.0.0-beta.3","prerelease":true}]""")
            });
        }
    }
}
