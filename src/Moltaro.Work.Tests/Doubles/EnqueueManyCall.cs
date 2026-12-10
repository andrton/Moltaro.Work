using System.Data.Common;

namespace Moltaro.Work.Tests.Doubles;

// The arguments of one call of IWorkStore.EnqueueManyAsync, as the store received them.
internal sealed record EnqueueManyCall(
    DbTransaction Transaction,
    IReadOnlyList<WorkEnqueueRequest> Requests,
    CancellationToken CancellationToken);
