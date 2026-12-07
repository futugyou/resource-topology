namespace Courtyard.Config;

public class EmulatorOptions
{
    public Route53ServiceOptions Services { get; set; } = new();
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