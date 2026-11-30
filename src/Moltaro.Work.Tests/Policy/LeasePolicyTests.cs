using Moltaro.Work.Policy;

namespace Moltaro.Work.Tests.Policy;

// When a worker's lease ends (rule 6 of concept section 3): its duration after the last claim or heartbeat that renewed
// it was sent, because the database counted the lease from its own now after that instant. That the lease is lost at
// its end itself is held where the end is compared: by the lease's token source, which LostLeaseTests hold, and by the
// heartbeat, which leaves out a lease whose end is reached.
public sealed class LeasePolicyTests
{
    private static readonly DateTimeOffset SentAt = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(30);

    [Fact]
    public void A_lease_ends_its_duration_after_its_renewal_was_sent()
    {
        Assert.Equal(SentAt + Lease, LeasePolicy.GetLeaseEnd(SentAt, Lease));
    }
}
