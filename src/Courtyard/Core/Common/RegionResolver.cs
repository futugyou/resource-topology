namespace Courtyard.Core.Common;

public sealed class RegionResolver
{
    private readonly string _defaultAccountId;
    private readonly RequestContextAccessor _requestContextAccessor;

    public RegionResolver(string defaultAccountId, RequestContextAccessor requestContextAccessor)
    {
        _defaultAccountId = defaultAccountId;
        _requestContextAccessor = requestContextAccessor;
    }

    public string GetAccountId()
    {
        return RequestContextAccessor.Current?.AccountId ?? _defaultAccountId;
    }
}