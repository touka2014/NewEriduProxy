namespace ServiceLib.Models.CoreConfigs;

/// <summary>A running main core can be tested via SOCKS or, with native TUN, via the OS routing table.</summary>
public sealed record MainCoreRoute(string ProfileId, int? SocksPort)
{
    public static MainCoreRoute? FromContexts(CoreConfigContext main, CoreConfigContext? pre)
    {
        var profileId = main.SourceProfileId ?? main.Node.IndexId;
        var inbound = main.AppConfig.Inbound.First();
        var front = pre ?? main;
        var usesMainPortAsUpstream = front.IsTunEnabled && front.Node.Address == Global.Loopback
            && front.Node.Port == inbound.LocalPort;
        if (main.RequireLoopbackInbound || (inbound.EnableMainInbound && !usesMainPortAsUpstream))
        {
            return new(profileId, inbound.LocalPort);
        }
        if (pre?.Node.Address == Global.Loopback)
        {
            return new(profileId, pre.Node.Port);
        }

        // A custom configuration or full template can supply its own inbound at the configured port.
        var template = main.FullConfigTemplate;
        if (main.Node.ConfigType == EConfigType.Custom || template is { Enabled: true }
            && (main.IsTunEnabled ? template.TunConfig : template.Config).IsNotEmpty())
        {
            return new(profileId, inbound.LocalPort);
        }
        return main.IsTunEnabled ? new(profileId, null) : null;
    }
}
