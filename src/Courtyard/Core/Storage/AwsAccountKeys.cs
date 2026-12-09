using CourtyardCore.Storage;

namespace Courtyard.Core.Storage;

public class AwsAccountKeys : IScopeKeyCodec
{
    public static readonly AwsAccountKeys Instance = new();
    private AwsAccountKeys()
    {
    }

    public string Prefix(string account)
    {
        return account + "/";
    }

    public string ScopeOf(string storedKey)
    {
       return HasAccountPrefix(storedKey)?storedKey[..12] :"";
    }

    public bool MigratesOnRead(string key)
    {
        return !HasAccountPrefix(key);
    }

    public bool LegacyInDefaultScope()
    {
        return true;
    }

    public static bool HasAccountPrefix(string key)
    {
        if (key.Length < 13 || key[12] != '/')
        {
            return false;
        }
        for (int i = 0; i < 12; i++)
        {
            char character = key[i];
            if (character < '0' || character > '9')
            {
                return false;
            }
        }
        return true;
    }
}