namespace Courtyard.Core.Common.Dns;

public record Target(string Address, int Port)
{
    public const int DEFAULT_DNS_PORT = 53;

    public Target(string address) : this(address, DEFAULT_DNS_PORT)
    {
    }
}

public record DnsForwardingRule
{
    public string DomainName { get; init; }
    public IReadOnlyList<Target> Targets { get; init; }

    public DnsForwardingRule(string domainName, IReadOnlyList<Target> targets)
    {
        DomainName = Normalize(domainName);
        Targets = targets.ToList().AsReadOnly();
    }

    public static DnsForwardingRule ForwardTo(String domainName, List<Target> targets)
    {
        return new DnsForwardingRule(domainName, targets);
    }

    public static DnsForwardingRule System(String domainName)
    {
        return new DnsForwardingRule(domainName, []);
    }

    public bool Forwards()
    {
        return Targets.Count > 0;
    }

    public bool Matches(string queryName)
    {
        if (string.IsNullOrEmpty(queryName))
        {
            return false;
        }

        if (string.IsNullOrEmpty(DomainName))
        {
            return true;
        }

        var query = Normalize(queryName);
        return DomainNames.IsWithin(query, DomainName);
    }

    public int Specificity()
    {
        return string.IsNullOrEmpty(DomainName) ? 0 : DomainName.Split("\\.").Length;
    }

    private static string Normalize(string name)
    {
        if (name == null)
        {
            return "";
        }
        var normalized = name.Trim().ToLower();
        while (normalized.EndsWith("."))
        {
            normalized = normalized[..^1];
        }
        return normalized;
    }
}