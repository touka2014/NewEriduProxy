namespace ServiceLib.Models.Dto;

public partial class ProfileItemModel : ReactiveObject
{
    public bool IsActive { get; set; }
    public string IndexId { get; set; }
    public EConfigType ConfigType { get; set; }
    public string Remarks { get; set; }
    public string Address { get; set; }
    public int Port { get; set; }
    public string Network { get; set; }
    public string StreamSecurity { get; set; }
    public string Subid { get; set; }
    public string SubRemarks { get; set; }
    public int Sort { get; set; }

    [Reactive]
    public partial int Delay { get; set; }

    public decimal Speed { get; set; }

    [Reactive]
    public partial string DelayVal { get; set; }

    [Reactive]
    public partial string SpeedVal { get; set; }

    [Reactive]
    public partial string IpInfo { get; set; }

    [Reactive]
    public partial string TodayUp { get; set; }

    [Reactive]
    public partial string TodayDown { get; set; }

    [Reactive]
    public partial string TotalUp { get; set; }

    [Reactive]
    public partial string TotalDown { get; set; }

    [Reactive]
    public partial string MixedPort { get; set; }

    private bool _allowLan;
    public bool AllowLan
    {
        get => _allowLan;
        set
        {
            if (_allowLan == value)
            {
                return;
            }
            this.RaiseAndSetIfChanged(ref _allowLan, value);
            if (IndexId.IsNotEmpty())
            {
                ProfileExManager.Instance.SetAllowLan(IndexId, value);
            }
        }
    }

    [Reactive]
    public partial bool IsParallelRunning { get; set; }

    [Reactive]
    public partial string ParallelStatus { get; set; }

    [Reactive]
    public partial string UploadSpeed { get; set; }

    [Reactive]
    public partial string DownloadSpeed { get; set; }

    public void UpdateParallelStatus(ParallelNodeStatusItem update)
    {
        IsParallelRunning = update.IsRunning;
        ParallelStatus = update.Message;
        UploadSpeed = update.IsRunning ? $"{Utils.HumanFy(update.UploadSpeed)}/s" : string.Empty;
        DownloadSpeed = update.IsRunning ? $"{Utils.HumanFy(update.DownloadSpeed)}/s" : string.Empty;
    }

    public void UpdateTrafficTotals(ServerSpeedItem update)
    {
        TodayDown = Utils.HumanFy(update.TodayDown);
        TodayUp = Utils.HumanFy(update.TodayUp);
        TotalDown = Utils.HumanFy(update.TotalDown);
        TotalUp = Utils.HumanFy(update.TotalUp);
    }

    public string GetSummary()
    {
        var summary = $"[{ConfigType}] {Remarks}";
        if (!ConfigType.IsComplexType())
        {
            summary += $"({Address}:{Port})";
        }

        return summary;
    }
}
