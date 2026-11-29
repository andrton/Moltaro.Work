using Moltaro.Work.Policy;
using Moltaro.Work.TestSupport;

namespace Moltaro.Work.Tests.Policy;

// When a worker counts a lease as lost (rule 6 of concept section 3): once the lease's duration has passed since the
// last claim or heartbeat that renewed it was sent, because the database counted the lease from its own now after that
// instant.
public sealed class LeasePolicyTests
{
    private static readonly DateTimeOffset SentAt = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(30);

    [Fact(Skip = SkipReason.NotImplemented)]
    public void A_lease_is_kept_until_its_duration_has_passed_since_its_renewal_was_sent()
    {
        Assert.False(LeasePolicy.IsLost(SentAt + Lease - TimeSpan.FromTicks(1), SentAt, Lease));
    }

    [Fact(Skip = SkipReason.NotImplemented)]
    public void A_lease_is_lost_once_its_duration_has_passed_since_its_renewal_was_sent()
    {
        Assert.True(LeasePolicy.IsLost(SentAt + Lease, SentAt, Lease));
        Assert.True(LeasePolicy.IsLost(SentAt + Lease + TimeSpan.FromHours(1), SentAt, Lease));
    }

    [Fact(Skip = SkipReason.NotImplemented)]
    public void A_lease_renewed_just_now_is_kept()
    {
        Assert.False(LeasePolicy.IsLost(SentAt, SentAt, Lease));
    }
}
