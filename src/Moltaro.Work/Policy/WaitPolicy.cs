namespace Moltaro.Work.Policy;

// How long a worker waits between its passes (rule 3 of concept section 3, W6, W7, W16). It decides from the time it
// is given and depends on nothing of the library.
internal static class WaitPolicy
{
    // By the client's clock; claimableAt is the now of the last look plus its UntilClaimable. With a free lane:
    // Claimable at claimableAt when it is at most idleBound away, else IdleBound at now plus idleBound; a reached
    // claimableAt counts as none when afterEmptyClaim, the look after a claim that took nothing at once after a look
    // that returned zero (W7). Without one: HandOn at claimableAt (W16), or null.
    public static WaitDeadline? GetDeadline(
        DateTimeOffset now,
        DateTimeOffset? claimableAt,
        TimeSpan idleBound,
        bool laneFree,
        bool afterEmptyClaim)
    {
        throw new NotSupportedException("The deadline of a worker's wait is not implemented yet.");
    }
}
