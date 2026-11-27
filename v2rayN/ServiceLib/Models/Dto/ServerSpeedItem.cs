namespace ServiceLib.Models.Dto;

public class ServerSpeedItem : ServerStatItem
{
    public bool IsParallel { get; set; }

    public long ProxyUp { get; set; }

    public long ProxyDown { get; set; }

    public long DirectUp { get; set; }

    public long DirectDown { get; set; }
}

public class TrafficItem
{
    public ulong Up { get; set; }

    public ulong Down { get; set; }
}
