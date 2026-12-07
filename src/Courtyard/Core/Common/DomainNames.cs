namespace Courtyard.Core.Common;

public static class DomainNames
{
    public static bool IsWithin(string name, string domain)
    {
        return name.Equals(domain) || name.EndsWith("." + domain);
    }
}