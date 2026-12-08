using System.Text.Json;

namespace Moltaro.Work.Samples.BatchHandler;

// The payload of an item of order line changes: the new quantity of one line of an order, as
// {"order":17,"line":3,"quantity":2}.
internal sealed record LineChange(long Order, int Line, int Quantity)
{
    // A payload that lacks a field is no line change, so the three are required.
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        RespectRequiredConstructorParameters = true,
    };

    // The change that the payload holds, or null when it holds none.
    public static LineChange? TryParse(string? payload)
    {
        if (payload is null)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<LineChange>(payload, Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public string ToPayload()
    {
        return JsonSerializer.Serialize(this, Json);
    }
}
