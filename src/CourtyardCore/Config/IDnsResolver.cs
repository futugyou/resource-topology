
using System.Collections.Immutable;

namespace CourtyardCore.Config;

public delegate DnsOutcome DnsResolverDelegate(DnsQuery query, DnsClient client);

public interface IDnsResolver
{
    DnsOutcome Resolve(DnsQuery query, DnsClient client);
}

public readonly record struct DnsClient(string Address, string EmulatorAddress);

public abstract record DnsOutcome
{
    private DnsOutcome() { }  

    public static readonly DnsOutcome Upstream = new UpstreamOutcome();

    public sealed record Answer(DnsResponse Response) : DnsOutcome;

    public sealed record Forward : DnsOutcome
    {
        public IReadOnlyList<DnsTarget> Targets { get; }

        public Forward(IEnumerable<DnsTarget> targets)
        {
            var list = ImmutableArray.CreateRange(targets ?? throw new ArgumentNullException(nameof(targets)));
            if (list.IsEmpty)
                throw new ArgumentException("Forwarding requires a target", nameof(targets));
            Targets = list;
        }
    }

    public sealed record UpstreamOutcome : DnsOutcome;
}