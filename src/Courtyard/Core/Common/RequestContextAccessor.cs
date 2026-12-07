namespace Courtyard.Core.Common;

public sealed class RequestContextAccessor
{
    private static readonly AsyncLocal<RequestContext?> CurrentContext = new();

    public static RequestContext? Current
    {
        get => CurrentContext.Value;
        set => CurrentContext.Value = value;
    }
}