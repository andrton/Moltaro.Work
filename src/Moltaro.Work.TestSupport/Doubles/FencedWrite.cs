using System.Data.Common;

namespace Moltaro.Work.TestSupport.Doubles;

// A fenced write that HandOutWorkStore was asked for: its name, "complete", "retry", "give-up" or "release", as
// ConformanceDatabase.WriteAsync names them; the item and the fence of its claim; its delay and its reason, where it has
// them; and its transaction, null for one of the store's own.
public sealed record FencedWrite(string Name, long ItemId, long Fence, TimeSpan? Delay, string? Reason, DbTransaction? Transaction);
