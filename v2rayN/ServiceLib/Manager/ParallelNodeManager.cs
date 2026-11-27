namespace ServiceLib.Manager;

public sealed class ParallelNodeManager
{
    private sealed record Runtime(ECoreType CoreType, ProcessService Process, ParallelStatisticsService Statistics, int MixedPort, int StatePort, bool AllowLan, string ConfigPath);

    private static readonly Lazy<ParallelNodeManager> InstanceHolder = new(() => new());
    private readonly ConcurrentDictionary<string, Runtime> _runtimes = new();
    private readonly SemaphoreSlim _gate = new(1, 1);

    public static ParallelNodeManager Instance => InstanceHolder.Value;

    private ParallelNodeManager()
    {
        try
        {
            foreach (var path in Directory.GetFiles(Utils.GetBinConfigPath(), "configParallel*.json"))
            {
                TryDeleteConfig(path);
            }
        }
        catch (Exception ex)
        {
            Logging.SaveLog("Unable to clean stale parallel configuration files", ex);
        }
    }

    public bool IsRunning(string indexId)
    {
        try
        {
            return _runtimes.TryGetValue(indexId, out var runtime) && !runtime.Process.HasExited;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    public int? GetMixedPort(string indexId) => _runtimes.TryGetValue(indexId, out var runtime) ? runtime.MixedPort : null;

    public async Task<RetResult> StartAsync(ProfileItem node, int mixedPort, bool allowLan)
    {
        await _gate.WaitAsync();
        try
        {
            return await StartCoreAsync(node?.IndexId, mixedPort, allowLan, false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<RetResult?> RestartIfRunningAsync(string indexId)
    {
        await _gate.WaitAsync();
        try
        {
            if (!_runtimes.TryGetValue(indexId, out var runtime) || runtime.Process.HasExited)
            {
                return null;
            }
            return await StartCoreAsync(indexId, runtime.MixedPort, runtime.AllowLan, true);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<RetResult> StartCoreAsync(string? indexId, int mixedPort, bool allowLan, bool restart)
    {
        var ret = new RetResult();
        string? generatedConfigPath = null;
        var keepGeneratedConfig = false;
        try
        {
            // Re-read the selection after acquiring the gate. Subscription updates replace profile IDs.
            var node = await AppManager.Instance.GetProfileItem(indexId);
            if (node == null)
            {
                ret.Msg = ResUI.PleaseSelectServer;
                return ret;
            }
            if (mixedPort is <= 0 or >= Global.MaxPort)
            {
                ret.Msg = $"Invalid mixed port: {mixedPort}";
                return ret;
            }
            if (node.ConfigType == EConfigType.Custom)
            {
                ret.Msg = "Custom configurations cannot safely use rewritten inbound ports. Use a standard node or custom outbound.";
                return ret;
            }
            if (_runtimes.TryGetValue(node.IndexId, out var current) && !current.Process.HasExited
                && !restart && current.MixedPort == mixedPort && current.AllowLan == allowLan)
            {
                ret.Success = true;
                ret.Msg = $"{node.Remarks} is already running on {(current.AllowLan ? "0.0.0.0" : "127.0.0.1")}:{current.MixedPort}";
                return ret;
            }
            if (current?.MixedPort == mixedPort)
            {
                await StopCoreAsync(node.IndexId);
            }
            if (ProfileExManager.Instance.IsReservedMixedPort(node.IndexId, mixedPort) || IsPortInUse(mixedPort))
            {
                ret.Msg = $"Port {mixedPort} is already in use or reserved";
                return ret;
            }

            var coreType = AppManager.Instance.GetCoreType(node, node.ConfigType);
            if (coreType is not (ECoreType.Xray or ECoreType.sing_box))
            {
                ret.Msg = $"Core {coreType} does not support parallel instances. Use Xray or sing-box.";
                return ret;
            }

            var appConfig = JsonUtils.DeepCopy(AppManager.Instance.Config);
            appConfig.TunModeItem.EnableTun = false;
            appConfig.GuiItem.EnableStatistics = true;
            appConfig.GuiItem.DisplayRealTimeSpeed = true;
            appConfig.Inbound.First().EnableMainInbound = true;
            appConfig.Inbound.First().LocalPort = mixedPort;
            appConfig.Inbound.First().SecondLocalPortEnabled = false;
            appConfig.Inbound.First().AllowLANConn = allowLan;

            var builderResult = await CoreConfigContextBuilder.Build(appConfig, node);
            if (!builderResult.Success)
            {
                ret.Msg = string.Join(Environment.NewLine, builderResult.ValidatorResult.Errors);
                return ret;
            }

            if (builderResult.Context.FullConfigTemplate is { Enabled: true, Config: { Length: > 0 } })
            {
                ret.Msg = $"Parallel start requires generated listeners. A full configuration template is active for {coreType}.";
                return ret;
            }

            var statePort = GetFreeStatePort(mixedPort);
            var context = builderResult.Context with
            {
                IsTunEnabled = false,
                ParallelProfileId = node.IndexId,
                LocalPortOverride = mixedPort,
                StatePortOverride = statePort,
                AllowLanOverride = allowLan
            };
            var fileName = string.Format(Global.CoreParallelConfigFileName, Utils.GetGuid(false));
            var configPath = Utils.GetBinConfigPath(fileName);
            generatedConfigPath = configPath;
            var generateResult = await CoreConfigHandler.GenerateClientConfig(context, configPath);
            if (!generateResult.Success)
            {
                return generateResult;
            }

            if (current != null && current.MixedPort != mixedPort)
            {
                await StopCoreAsync(node.IndexId);
            }
            var process = await CoreManager.Instance.StartParallelCore(context, fileName);
            if (process == null)
            {
                ret.Msg = ResUI.FailedToRunCore;
                return ret;
            }

            var statistics = new ParallelStatisticsService(node.IndexId, context.RunCoreType, statePort,
                async update =>
                {
                    Publish(node.IndexId, mixedPort, true, update.ProxyUp, update.ProxyDown, "Running");
                    await StatisticsManager.Instance.UpdateParallelServerStat(update);
                });
            var runtime = new Runtime(context.RunCoreType, process, statistics, mixedPort, statePort, allowLan, configPath);
            _runtimes[node.IndexId] = runtime;
            keepGeneratedConfig = true;
            ProfileExManager.Instance.SetMixedPort(node.IndexId, mixedPort);
            if (!restart)
            {
                ProfileExManager.Instance.SetAllowLan(node.IndexId, allowLan);
            }
            Publish(node.IndexId, mixedPort, true, 0, 0, "Running");
            _ = MonitorAsync(node.IndexId, runtime);

            ret.Success = true;
            ret.Msg = $"{node.Remarks} started: mixed://{(allowLan ? "0.0.0.0" : "127.0.0.1")}:{mixedPort}";
            return ret;
        }
        catch (Exception ex)
        {
            Logging.SaveLog(nameof(ParallelNodeManager), ex);
            ret.Msg = ex.Message;
            return ret;
        }
        finally
        {
            if (!keepGeneratedConfig && generatedConfigPath.IsNotEmpty())
            {
                TryDeleteConfig(generatedConfigPath);
            }
        }
    }

    public async Task StopAsync(string indexId)
    {
        await _gate.WaitAsync();
        try
        {
            await StopCoreAsync(indexId);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task StopCoreAsync(string indexId, string message = "Stopped")
    {
        if (!_runtimes.TryRemove(indexId, out var runtime))
        {
            return;
        }
        await runtime.Statistics.DisposeAsync();
        await runtime.Process.StopAsync();
        runtime.Process.Dispose();
        TryDeleteConfig(runtime.ConfigPath);
        Publish(indexId, runtime.MixedPort, false, 0, 0, message);
    }

    public async Task StopAllAsync()
    {
        await _gate.WaitAsync();
        try
        {
            foreach (var indexId in _runtimes.Keys.ToList())
            {
                await StopCoreAsync(indexId);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task MonitorAsync(string indexId, Runtime expected)
    {
        while (true)
        {
            await Task.Delay(1500);
            await _gate.WaitAsync();
            try
            {
                if (!_runtimes.TryGetValue(indexId, out var current) || !ReferenceEquals(current, expected))
                {
                    return;
                }
                if (expected.Process.HasExited)
                {
                    await StopCoreAsync(indexId, "Core exited");
                    return;
                }
            }
            finally
            {
                _gate.Release();
            }
        }
    }

    public async Task UpgradeCoresAsync(HashSet<ECoreType> types, Func<Task> upgrade)
    {
        await _gate.WaitAsync();
        try
        {
            foreach (var (id, runtime) in _runtimes)
            {
                if (types.Contains(runtime.CoreType))
                {
                    await StopCoreAsync(id);
                }
            }
            await upgrade();
        }
        finally
        {
            _gate.Release();
        }
    }

    private int GetFreeStatePort(int mixedPort)
    {
        var candidate = 32000;
        while (candidate == mixedPort || _runtimes.Values.Any(x => x.StatePort == candidate)
            || ProfileExManager.Instance.IsReservedMixedPort(string.Empty, candidate) || IsPortInUse(candidate))
        {
            candidate++;
        }
        return candidate;
    }

    private static bool IsPortInUse(int port)
    {
        var properties = IPGlobalProperties.GetIPGlobalProperties();
        return properties.GetActiveTcpListeners().Any(x => x.Port == port)
               || properties.GetActiveUdpListeners().Any(x => x.Port == port);
    }

    private static void TryDeleteConfig(string? path)
    {
        try
        {
            if (path.IsNotEmpty() && File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex)
        {
            Logging.SaveLog($"Unable to delete parallel configuration file: {path}", ex);
        }
    }

    private static void Publish(string indexId, int mixedPort, bool running, long upload, long download, string message)
    {
        AppEvents.ParallelNodeStatusChanged.Publish(new ParallelNodeStatusItem
        {
            IndexId = indexId,
            MixedPort = mixedPort,
            IsRunning = running,
            UploadSpeed = upload,
            DownloadSpeed = download,
            Message = message
        });
    }
}
