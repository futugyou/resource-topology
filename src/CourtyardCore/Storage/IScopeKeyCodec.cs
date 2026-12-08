namespace CourtyardCore.Storage;

public interface IScopeKeyCodec
{
    string Prefix(string scope);
    string ScopeOf(string storedKey);
    bool MigratesOnRead(string key)
    {
        return false;
    }
    bool LegacyInDefaultScope()
    {
        return false;
    }
}