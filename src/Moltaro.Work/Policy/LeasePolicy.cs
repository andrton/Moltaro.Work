namespace Moltaro.Work.Policy;

// When a worker counts the lease of one of its claims as lost (rule 6 of concept section 3). It decides from the time it
// is given and depends on nothing of the library.
internal static class LeasePolicy
{
    // Lost once leaseDuration has passed, by the client's clock, since the last claim or heartbeat that renewed the
    // lease was sent: the database counted the lease from its own now after that instant.
    public static bool IsLost(DateTimeOffset now, DateTimeOffset renewalSentAt, TimeSpan leaseDuration)
    {
        throw new NotSupportedException("The loss of a lease is not implemented yet.");
    }
}
