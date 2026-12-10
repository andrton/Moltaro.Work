namespace Moltaro.Work;

// The rules that several public members share, so that each rule lives once. The schemas of the providers rely on the
// rules of names, keys, scopes, payloads and reasons: their column lengths, their binary collations and their text
// without U+0000. The queue and the worker share the checks of options. Each check reports the ParamName it is given;
// a check of an enqueue's argument starts its message with the messageStart it is given, by which a batch enqueue
// names the request.
internal static class WorkChecks
{
    private const int MaxQueueNameLength = 100;

    private const int MaxKeyLength = 200;

    private const int MaxReasonLength = 4000;

    // The longest TimeSpan of a queue's options, and the longest delay of an enqueue and of a defer.
    internal static readonly TimeSpan LongestQueueTime = TimeSpan.FromDays(3650);

    // The longest timer of TimeProvider: the most a TimeSpan of a worker's options may be.
    internal static readonly TimeSpan LongestTimer = TimeSpan.FromMilliseconds(uint.MaxValue - 1);

    internal static void CheckQueueName(string name, string paramName)
    {
        ArgumentNullException.ThrowIfNull(name, paramName);

        if (name.Length is 0 or > MaxQueueNameLength || !name.All(IsQueueNameCharacter))
        {
            throw new ArgumentException(
                $"A queue name is 1 to {MaxQueueNameLength} characters, each one of A-Z a-z 0-9 _ -.",
                paramName);
        }
    }

    // A key and a scope share one rule. The trailing space is refused because SQL Server ignores it when it compares.
    internal static void CheckKeyOrScope(string value, string paramName, string messageStart = "")
    {
        bool fits = value.Length is > 0 and <= MaxKeyLength
            && value[^1] != ' '
            && !value.Any(char.IsControl)
            && !HasUnpairedSurrogate(value);

        if (!fits)
        {
            throw new ArgumentException(
                $"{messageStart}A key or a scope is 1 to {MaxKeyLength} characters, with no control character and no unpaired surrogate, and does not end with a space.",
                paramName);
        }
    }

    internal static void CheckPayload(string payload, string paramName, string messageStart = "")
    {
        if (!IsStorableText(payload))
        {
            throw new ArgumentException($"{messageStart}A payload contains no U+0000 and no unpaired surrogate.", paramName);
        }
    }

    // A reason is stored as text, as a payload is; an empty one would say nothing about the item.
    internal static void CheckReason(string reason, string paramName)
    {
        if (reason.Length == 0 || !IsStorableText(reason))
        {
            throw new ArgumentException("A reason is not empty and contains no U+0000 and no unpaired surrogate.", paramName);
        }
    }

    // The reason the worker writes with a retry or a give-up: U+0000 and each unpaired surrogate replaced with U+FFFD,
    // so that every provider stores it, and at most 4000 characters, the length of SQL Server's column, 3999 when the
    // 4000th is a high surrogate. Once replaced, every surrogate left is paired, so only that cut could split a pair.
    internal static string CutReason(string reason)
    {
        char[]? replaced = null;

        for (int index = 0; index < reason.Length; index++)
        {
            char character = reason[index];

            if (char.IsHighSurrogate(character) && index + 1 < reason.Length && char.IsLowSurrogate(reason[index + 1]))
            {
                // A pair: its low half is skipped.
                index++;
            }
            else if (character == '\0' || char.IsSurrogate(character))
            {
                replaced ??= reason.ToCharArray();
                replaced[index] = '\uFFFD';
            }
        }

        string storable = replaced is null ? reason : new string(replaced);

        if (storable.Length <= MaxReasonLength)
        {
            return storable;
        }

        int length = char.IsHighSurrogate(storable[MaxReasonLength - 1]) ? MaxReasonLength - 1 : MaxReasonLength;

        return storable[..length];
    }

    // The delay of an enqueue and of a defer, counted from the database's now: zero, at once, to the longest queue
    // time.
    internal static void CheckDelay(TimeSpan delay, string paramName, string messageStart = "")
    {
        if (delay < TimeSpan.Zero || delay > LongestQueueTime)
        {
            throw new ArgumentOutOfRangeException(paramName, delay, $"{messageStart}A delay is zero to 3650 days.");
        }
    }

    internal static void CheckTimeSpan(TimeSpan value, TimeSpan longest, string paramName)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(value, TimeSpan.Zero, paramName);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(value, longest, paramName);
    }

    internal static void CheckRange(int value, int lowest, int highest, string paramName)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(value, lowest, paramName);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(value, highest, paramName);
    }

    private static bool IsQueueNameCharacter(char character)
    {
        return char.IsAsciiLetterOrDigit(character) || character is '_' or '-';
    }

    // U+0000 is refused because PostgreSQL cannot store it in text, an unpaired surrogate because UTF-8 cannot encode it.
    private static bool IsStorableText(string value)
    {
        return !value.Contains('\0') && !HasUnpairedSurrogate(value);
    }

    private static bool HasUnpairedSurrogate(string value)
    {
        for (int index = 0; index < value.Length; index++)
        {
            char character = value[index];

            if (char.IsHighSurrogate(character) && index + 1 < value.Length && char.IsLowSurrogate(value[index + 1]))
            {
                // A pair: its low half is skipped.
                index++;
            }
            else if (char.IsSurrogate(character))
            {
                return true;
            }
        }

        return false;
    }
}
