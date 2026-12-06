namespace Moltaro.Work.Policy;

// What a worker does when the deadline of its wait is reached before a signal (the remarks of WorkWorker.RunAsync).
internal enum WaitDeadlineEnum
{
    // The time at which the last look said an item becomes claimable: the worker claims for its free lanes.
    Claimable = 1,

    // The idle bound, when nothing is known to become claimable sooner: the worker looks (rule 3).
    IdleBound = 2,

    // A claimable time reached while no lane is free: the worker sets the queue's key once for that time, so that
    // another member of the group takes the item.
    HandOn = 3,

    // The time at which the last look said an item expires: the worker deletes a batch of expired items, with a free
    // lane or without one (rule 11).
    Expired = 4,

    // The time at which a report of a dead item may be taken, by the last look or by a report due since: the worker
    // takes reports for its free lanes. A claimable time of the same instant goes first, so that after the look of a
    // lane that a report freed an item has the first chance, and reports and items take turns on a lane.
    Report = 5,
}
