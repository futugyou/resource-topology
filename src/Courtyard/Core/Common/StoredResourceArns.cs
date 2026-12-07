using System.Text;

namespace Courtyard.Core.Common;


public interface IStoredResourceArns
{
    string Namespace();

    string Find(string type, List<string> names, string region, CancellationToken token = default);

    string ResolveStoredArn(string arn, CancellationToken token = default)
    {
        return "";
    }

    List<string> Through(string member, string value, string region, CancellationToken token = default)
    {
        return [];
    }

    string Recorded(string arn, string member, CancellationToken token = default)
    {
        return "";
    }

    Dictionary<string, string> StoredTags(string arn, CancellationToken token = default)
    {
        return [];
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

    string SignedBy(string accessKeyId, CancellationToken token = default)
    {
        return "";
    }

    bool Usable(string arn)
    {
        return true;
    }

    bool GrantsItsAccountThroughServices(string arn)
    {
        return false;
    }

    string FindInAccount(string type, List<string> names, string account, string region, CancellationToken token = default)
    {
        return "";
    }

    string FindDefault(string type, string region, CancellationToken token = default)
    {
        return "";
    }

    string FindImplicitDefault(string type, string region, CancellationToken token = default)
    {
        return FindDefault(type, region, token);
    }

    bool ReachedInItsAccount(string arn, string accountId)
    {
        return false;
    }

    string FindByMembers(string type, List<string> names, string region, CancellationToken token = default)
    {
        return Find(type, names, region, token);
    }

    string FindByMembers(string type, List<string> members, List<string> names, String region, CancellationToken token = default)
    {
        return FindByMembers(type, names, region, token);
    }
}