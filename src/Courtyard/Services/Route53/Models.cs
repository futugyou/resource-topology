namespace Courtyard.Services.Route53;

public class AliasTarget
{
    public required string HostedZoneId { get; set; }
    public required string DnsName { get; set; }
    public required bool EvaluateTargetHealth { get; set; }
}

public class ChangeInfo
{
    public required string Id { get; set; }
    public required string Status { get; set; }
    public required string SubmittedAt { get; set; }
    public required string Comment { get; set; }

    public ChangeInfo() { }

    public ChangeInfo(string id, string submittedAt, string comment)
    {
        Id = id;
        Status = "INSYNC";
        SubmittedAt = submittedAt;
        Comment = comment;
    }
}

public record DelegationSet(string Id, string CallerReference, List<string> NameServers) { }

public class HealthCheck
{

    public required string Id { get; set; }
    public required string CallerReference { get; set; }
    public required HealthCheckConfig Config { get; set; }
    public required long HealthCheckVersion { get; set; }
    public required string RequestSettings { get; set; }

    public HealthCheck() { }

    public HealthCheck(string id, string callerReference, HealthCheckConfig config, string requestSettings)
    {
        Id = id;
        CallerReference = callerReference;
        Config = config;
        RequestSettings = requestSettings;
        HealthCheckVersion = 1;
    }
}

public class HealthCheckConfig
{

    public required string Type { get; set; }
    public required string IpAddress { get; set; }
    public required int Port { get; set; }
    public required string ResourcePath { get; set; }
    public required string FullyQualifiedDomainName { get; set; }
    public required int RequestInterval { get; set; }
    public required int FailureThreshold { get; set; }
}

public class HostedZone
{

    public required string Id { get; set; }
    public required string Name { get; set; }
    public required string CallerReference { get; set; }
    public required string Comment { get; set; }
    public required bool PublicZone { get; set; }
    public required int ResourceRecordSetCount { get; set; }

    public string OwnerAccountId { get; set; } = "";
    public string DelegationSetId { get; set; } = "";
    public List<string> DelegationNameServers { get; set; } = [];
    public List<VpcAssociation> VpcAssociations { get; set; } = [];

    public HostedZone() { }

    public HostedZone(string id, string name, string callerReference, string comment, bool publicZone)
    {
        Id = id;
        Name = name;
        CallerReference = callerReference;
        Comment = comment;
        PublicZone = publicZone;
        ResourceRecordSetCount = 2;
    }

    public HostedZone(string id, string name, string callerReference, string comment, VpcAssociation vpcAssociation) : this(id, name, callerReference, comment, vpcAssociation != null)
    {
        if (vpcAssociation != null)
        {
            VpcAssociations.Add(vpcAssociation);
        }
    }

}

public class VpcAssociation
{

    public required string VpcId { get; set; }
    public required string VpcRegion { get; set; }
    public string OwnerAccountId { get; set; } = "";

    public VpcAssociation() { }

    public VpcAssociation(string vpcId, string vpcRegion)
    {
        VpcId = vpcId;
        VpcRegion = vpcRegion;
    }
}


public class ResourceRecord
{

    public required string Value { get; set; }

    public ResourceRecord() { }

    public ResourceRecord(string value)
    {
        Value = value;
    }
}


public class ResourceRecordSet
{

    public string Name { get; set; } = "";
    public string Type { get; set; } = "";
    public long Ttl { get; set; } = 0;
    public List<ResourceRecord> Records { get; set; } = [];
    public AliasTarget AliasTarget { get; set; } = null!;
    public long Weight { get; set; } = 0;
    public string Region { get; set; } = "";
    public string SetIdentifier { get; set; } = "";
    public string Failover { get; set; } = "";
    public string HealthCheckId { get; set; } = "";
    public bool MultiValueAnswer { get; set; } = false;

    public ResourceRecordSet() { }

    public ResourceRecordSet(ResourceRecordSet source)
    {
        Name = source.Name;
        Type = source.Type;
        Ttl = source.Ttl;
        Records = source.Records;
        AliasTarget = source.AliasTarget;
        Weight = source.Weight;
        Region = source.Region;
        SetIdentifier = source.SetIdentifier;
        Failover = source.Failover;
        HealthCheckId = source.HealthCheckId;
        MultiValueAnswer = source.MultiValueAnswer;
    }
}