namespace ServiceLib.Handler;

public static class ConnectionHandler
{
    private static readonly string _tag = "ConnectionHandler";

    /// <summary>
    /// Runs ping and IP checks.
    /// </summary>
    public static Task<AvailabilityCheckResult> RunAvailabilityCheck()
        => CoreManager.Instance.ActiveRoute is { } route
            ? RunAvailabilityCheck(route)
            : Task.FromResult(new AvailabilityCheckResult(-1, Global.None));

    public static async Task<AvailabilityCheckResult> RunAvailabilityCheck(MainCoreRoute route)
    {
        using var download = new DownloadService
        {
            Handler = route.SocksPort is int port
                ? HttpClientHelper.CreateProxySocketsHttpHandler(port, new())
                : HttpClientHelper.CreateSocketsHttpHandler(false, new()),
            DisposeHandler = true,
        };
        using var client = new HttpClient(download.Handler, disposeHandler: false);
        var time = await GetRealPingTimeInfo(client);
        var ip = time > 0 ? await GetIPInfo(download) : null;
        return new AvailabilityCheckResult(time, ip?.ToString() ?? Global.None);
    }

    public static async Task<bool> WaitForSocksPort(int port, Func<bool>? isRunning = null,
        bool retry = true, CancellationToken cancellationToken = default)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(Global.LocalFetch);
        var reply = new byte[2];
        ReadOnlyMemory<byte> greeting = new byte[] { 5, 1, 0 };
        while (!deadline.IsCancellationRequested && (isRunning?.Invoke() ?? true))
        {
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            attempt.CancelAfter(TimeSpan.FromMilliseconds(500));
            try
            {
                using var tcp = new TcpClient();
                await tcp.ConnectAsync(Global.Loopback, port, attempt.Token);
                var stream = tcp.GetStream();
                await stream.WriteAsync(greeting, attempt.Token);
                await stream.ReadExactlyAsync(reply, attempt.Token);
                if (reply[0] == 5 && reply[1] == 0)
                {
                    return isRunning?.Invoke() ?? true;
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or IOException)
            {
                // The core may begin accepting connections before it can complete a SOCKS greeting.
            }
            if (!retry || deadline.IsCancellationRequested)
            {
                break;
            }
            await Task.Delay(50, cancellationToken);
        }
        cancellationToken.ThrowIfCancellationRequested();
        return false;
    }

    /// <summary>
    /// Measures real ping time using configured test URL.
    /// </summary>
    private static async Task<int> GetRealPingTimeInfo(HttpClient client)
    {
        var responseTime = -1;
        try
        {
            for (var i = 0; i < 2; i++)
            {
                responseTime = await GetRealPingTime(client);
                if (responseTime > 0)
                {
                    break;
                }
                await Task.Delay(500);
            }
        }
        catch (Exception ex)
        {
            Logging.SaveLog(_tag, ex);
            return -1;
        }
        return responseTime;
    }

    /// <summary>
    /// Measures response time by sending HTTP requests through proxy.
    /// </summary>
    public static async Task<int> GetRealPingTime(bool useProxy, CancellationToken cancellationToken = default)
    {
        var responseTime = -1;
        try
        {
            using var client = HttpClientHelper.Instance.GetHttpClient(useProxy);
            responseTime = await GetRealPingTime(client, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Ignore
        }
        return responseTime;
    }

    public static async Task<int> GetRealPingTime(HttpClient client, CancellationToken cancellationToken = default)
    {
        var url = AppManager.Instance.Config.SpeedTestItem.SpeedPingTestUrl;
        var responseTime = -1;
        try
        {
            using var timeoutCts = new CancellationTokenSource();
            timeoutCts.CancelAfter(Global.LocalFetch);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
            var linkedToken = linkedCts.Token;

            List<int> oneTime = [];
            for (var i = 0; i < 2; i++)
            {
                var timer = Stopwatch.StartNew();
                using var response = await client.GetAsync(url, linkedToken).ConfigureAwait(false);
                timer.Stop();
                oneTime.Add((int)timer.Elapsed.TotalMilliseconds);
                await Task.Delay(100, linkedToken);
            }
            responseTime = oneTime.Where(x => x > 0).OrderBy(x => x).FirstOrDefault();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Ignore
        }
        return responseTime;
    }

    public static async Task<IpInfoResult?> GetIPInfo(DownloadService downloadHandle, CancellationToken cancellationToken = default)
    {
        try
        {
            var url = AppManager.Instance.Config.SpeedTestItem.IPAPIUrl;
            if (url.IsNullOrEmpty())
            {
                return null;
            }

            var result = await downloadHandle.TryDownloadString(url, cancellationToken);
            if (result == null)
            {
                return null;
            }

            var ipInfo = JsonUtils.Deserialize<IPAPIInfo>(result);
            if (ipInfo == null)
            {
                return null;
            }

            var ip = ipInfo.ip ?? ipInfo.clientIp ?? ipInfo.ip_addr ?? ipInfo.query;
            var country = ipInfo.country_code ?? ipInfo.country ?? ipInfo.countryCode ?? ipInfo.location?.country_code ?? "unknown";

            return new IpInfoResult(country, ip);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }
}
