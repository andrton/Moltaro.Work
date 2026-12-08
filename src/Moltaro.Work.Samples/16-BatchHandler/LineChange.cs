using System.Text.Json;

namespace Moltaro.Work.Samples.BatchHandler;

// The payload of an item of order line changes: the new quantity of one line of an order, as
// {"order":17,"line":3,"quantity":2}.
internal sealed record LineChange(long Order, int Line, int Quantity)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static LineChange Parse(string payload)
    {
        return JsonSerializer.Deserialize<LineChange>(payload, Json)
            ?? throw new FormatException("The payload of a line change is null.");
    }

    public string ToPayload()
    {
        return JsonSerializer.Serialize(this, Json);
    }
}
