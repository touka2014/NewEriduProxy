using System.Net.WebSockets;

namespace ServiceLib.Services.Statistics;

public sealed class ParallelStatisticsService : IAsyncDisposable
{
    private const long LinkBase = 1024;
    private readonly string _indexId;
    private readonly ECoreType _coreType;
    private readonly int _statePort;
    private readonly Func<ServerSpeedItem, Task> _updateFunc;
    private readonly CancellationTokenSource _cts = new();
    private ServerSpeedItem _last = new();
    private readonly Task _worker;

    public ParallelStatisticsService(string indexId, ECoreType coreType, int statePort, Func<ServerSpeedItem, Task> updateFunc)
    {
        _indexId = indexId;
        _coreType = coreType;
        _statePort = statePort;
        _updateFunc = updateFunc;
        _worker = RunAsync(_cts.Token);
    }

    private async Task RunAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(500, token).ConfigureAwait(false);
            if (_coreType == ECoreType.sing_box)
            {
                await RunSingboxAsync(token);
            }
            else
            {
                await RunXrayAsync(token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
    }

    private async Task RunXrayAsync(CancellationToken token)
    {
        var url = $"{Global.HttpProtocol}{Global.Loopback}:{_statePort}/debug/vars";
        using var client = HttpClientHelper.Instance.GetHttpClient(false);
        while (!token.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(1000, token);
                var result = await client.GetStringAsync(url, token).ConfigureAwait(false);
                var source = JsonUtils.Deserialize<V2rayMetricsVars>(result);
                if (source?.stats?.outbound == null)
                {
                    continue;
                }

                var total = new ServerSpeedItem();
                foreach (var key in source.stats.outbound.Keys.Cast<string>().Where(x => x.StartsWith(Global.ProxyTag)))
                {
                    var value = source.stats.outbound[key];
                    var link = JsonUtils.Deserialize<V2rayMetricsVarsLink>(value?.ToString() ?? string.Empty);
                    total.ProxyUp += (link?.uplink ?? 0) / LinkBase;
                    total.ProxyDown += (link?.downlink ?? 0) / LinkBase;
                }

                if (total.ProxyUp < _last.ProxyUp || total.ProxyDown < _last.ProxyDown)
                {
                    _last = total;
                    continue;
                }

                var update = new ServerSpeedItem
                {
                    IndexId = _indexId,
                    ProxyUp = total.ProxyUp - _last.ProxyUp,
                    ProxyDown = total.ProxyDown - _last.ProxyDown
                };
                _last = total;
                await _updateFunc(update);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                break;
            }
            catch
            {
                // The core may still be starting; retry on the next tick.
            }
        }
    }

    private async Task RunSingboxAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                using var webSocket = new ClientWebSocket();
                await webSocket.ConnectAsync(new Uri($"ws://{Global.Loopback}:{_statePort}/traffic"), token);
                var buffer = new byte[2048];
                while (webSocket.State == WebSocketState.Open && !token.IsCancellationRequested)
                {
                    var result = await webSocket.ReceiveAsync(buffer, token);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        break;
                    }
                    var traffic = JsonUtils.Deserialize<TrafficItem>(Encoding.UTF8.GetString(buffer, 0, result.Count));
                    if (traffic == null)
                    {
                        continue;
                    }
                    await _updateFunc(new ServerSpeedItem
                    {
                        IndexId = _indexId,
                        ProxyUp = (long)(traffic.Up / 1000),
                        ProxyDown = (long)(traffic.Down / 1000)
                    });
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                await Task.Delay(1000, token);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync();
        try
        {
            await _worker;
        }
        catch (Exception ex)
        {
            Logging.SaveLog(nameof(ParallelStatisticsService), ex);
        }
        finally
        {
            _cts.Dispose();
        }
    }
}
