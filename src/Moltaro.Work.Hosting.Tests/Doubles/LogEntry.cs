using Microsoft.Extensions.Logging;

namespace Moltaro.Work.Hosting.Tests.Doubles;

// One log line as a logger provider received it: its event, its structured values, and its exception.
internal sealed record LogEntry(EventId EventId, IReadOnlyDictionary<string, object?> Values, Exception? Exception);
