namespace Moltaro.Work.Policy;

// When the lease of one of a worker's claims ends (rule 6 of concept section 3). It decides from the time it is given
// and depends on nothing of the library.
internal static class LeasePolicy
{
    // The end of a lease by the client's clock: leaseDuration after the claim or heartbeat that last renewed it was
    // sent, because the database counted the lease from its own now after that instant. It is lost from then on.
    public static DateTimeOffset GetLeaseEnd(DateTimeOffset renewalSentAt, TimeSpan leaseDuration)
    {
        return renewalSentAt + leaseDuration;
    }
}
