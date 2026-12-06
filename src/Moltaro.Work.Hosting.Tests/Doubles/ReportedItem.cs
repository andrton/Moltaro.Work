namespace Moltaro.Work.Hosting.Tests.Doubles;

// One report of a dead item as its handler received it: the item, its reason, and the provider of the scope the handler
// was resolved in.
internal sealed record ReportedItem(WorkItem Item, string Reason, IServiceProvider Services);
