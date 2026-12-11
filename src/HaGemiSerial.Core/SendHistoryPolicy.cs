namespace HaGemiSerial.Core;

/// <summary>D2: send-history de-dup (move-to-front) and bounded capacity.</summary>
public static class SendHistoryPolicy
{
    public static void Apply(IList<string> history, string payload, int limit)
    {
        if (limit <= 0 || string.IsNullOrEmpty(payload))
        {
            return;
        }

        var existing = -1;
        for (var i = 0; i < history.Count; i++)
        {
            if (string.Equals(history[i], payload, StringComparison.Ordinal))
            {
                existing = i;
                break;
            }
        }

        if (existing >= 0)
        {
            history.RemoveAt(existing);
        }

        history.Insert(0, payload);
        while (history.Count > limit)
        {
            history.RemoveAt(history.Count - 1);
        }
    }
}
