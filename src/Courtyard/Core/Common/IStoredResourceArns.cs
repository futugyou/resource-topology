using System.Text;

namespace Courtyard.Core.Common;


public interface IStoredResourceArns
{
    string Namespace();

    Task<string> FindAsync(string type, List<string> names, string region, CancellationToken token = default);

    Task<string> ResolveStoredArnAsync(string arn, CancellationToken token = default)
    {
        return Task.FromResult("");
    }

    Task<List<string>> ThroughAsync(string member, string value, string region, CancellationToken token = default)
    {
        return Task.FromResult<List<string>>([]);
    }

    Task<string> RecordedAsync(string arn, string member, CancellationToken token = default)
    {
        return Task.FromResult("");
    }

    Task<Dictionary<string, string>> StoredTagsAsync(string arn, CancellationToken token = default)
    {
        return Task.FromResult<Dictionary<string, string>>([]);
    }

    string Encoded(string variable, string value)
    {
        return PercentEncoded(value, false);
    }

    static string PercentEncoded(string value, bool lowerCase)
    {
        var encoded = new StringBuilder();

        foreach (var c in Encoding.UTF8.GetBytes(value))
        {
            if (c >= 'A' && c <= 'Z' || c >= 'a' && c <= 'z' || c >= '0' && c <= '9'
                      || c == '-' || c == '.' || c == '_' || c == '~' || c == '/')
            {
                encoded.Append(c);
            }
            else
            {
                encoded.Append('%').Append(string.Format(lowerCase ? "%02x" : "%02X", c));
            }
        }

        return encoded.ToString();
    }


    static Dictionary<string, string> WithEmptyValues(Dictionary<string, string> tags)
    {
        Dictionary<string, string> copy = [];
        foreach (var tag in tags)
        {
            copy[tag.Key] = tag.Value ?? "";
        }

        return copy;
    }

    public record Statement(string Verb, Dictionary<string, string> Names) { }

    Statement? GetStatement(string statement)
    {
        return null;
    }

    Task<string> SignedByAsync(string accessKeyId, CancellationToken token = default)
    {
        return Task.FromResult("");
    }

    bool Usable(string arn)
    {
        return true;
    }

    bool GrantsItsAccountThroughServices(string arn)
    {
        return false;
    }

    Task<string> FindInAccountAsync(string type, List<string> names, string account, string region, CancellationToken token = default)
    {
        return Task.FromResult("");
    }

    Task<string> FindDefaultAsync(string type, string region, CancellationToken token = default)
    {
        return Task.FromResult("");
    }

    Task<string> FindImplicitDefaultAsync(string type, string region, CancellationToken token = default)
    {
        return FindDefaultAsync(type, region, token);
    }

    bool ReachedInItsAccount(string arn, string accountId)
    {
        return false;
    }

    Task<string> FindByMembersAsync(string type, List<string> names, string region, CancellationToken token = default)
    {
        return FindAsync(type, names, region, token);
    }

    Task<string> FindByMembersAsync(string type, List<string> members, List<string> names, String region, CancellationToken token = default)
    {
        return FindByMembersAsync(type, names, region, token);
    }
}