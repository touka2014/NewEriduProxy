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
