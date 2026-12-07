namespace Courtyard.Config;

public class EmulatorOptions
{
    public Route53ServiceOptions Services { get; set; } = new();
    public DnsOptions Dns { get; set; } = new();
}

public class DnsOptions
{
    public List<string> ExtraSuffixes { get; set; } = [];
    public bool ContainerFallbackEnabled { get; set; } = true;
    public List<string> ContainerFallbackServers { get; set; } = ["8.8.8.8", "8.8.4.4"];
    public bool SpoofAwsEndpoints { get; set; } = false;
    public int? HostPort { get; set; }
    public bool BridgeListenerEnabled { get; set; } = true;
}

public sealed class Route53ServiceOptions
{
    public bool Enabled { get; set; } = true;

    public string? DefaultNameserver1 { get; set; }
    public string? DefaultNameserver2 { get; set; }
    public string? DefaultNameserver3 { get; set; }
    public string? DefaultNameserver4 { get; set; }

    public long VpcAssociationControlPlaneDelayMs { get; set; } = 0;
}