namespace IPop.Web.Components.Chat;

public readonly record struct ChatWindowSlice(int Start, int End)
{
    public int Count => Math.Max(0, End - Start);
}

/// <summary>
/// Pure window-slicing math for <see cref="ChatMessageList"/> so unit tests can verify tail,
/// incremental shift, jump, and prepend transitions without a DOM.
/// </summary>
public static class ChatWindowRange
{
    public const int WindowSize = 200;
    public const int ShiftStep = 16;
    public const int DefaultRowHeightPx = 80;

    public static ChatWindowSlice Tail(int total)
    {
        if (total <= 0) return new(0, 0);
        var start = Math.Max(0, total - WindowSize);
        return new(start, total);
    }

    public static ChatWindowSlice CenterAt(int index, int total)
    {
        if (total <= 0) return new(0, 0);
        var clamped = Math.Clamp(index, 0, total - 1);
        var start = Math.Clamp(clamped - WindowSize / 2, 0, Math.Max(0, total - WindowSize));
        var end = Math.Min(total, start + WindowSize);
        return new(start, end);
    }

    public static ChatWindowSlice Shift(ChatWindowSlice current, int dir, int total)
    {
        if (total <= 0) return new(0, 0);
        var maxStart = Math.Max(0, total - WindowSize);
        var start = dir < 0
            ? Math.Max(0, current.Start - ShiftStep)
            : Math.Min(maxStart, current.Start + ShiftStep);
        var end = Math.Min(total, start + WindowSize);
        return new(start, end);
    }

    public static ChatWindowSlice SyncTotal(ChatWindowSlice current, int prevTotal, int newTotal, bool prepended = false)
    {
        if (newTotal <= 0) return new(0, 0);
        if (newTotal <= WindowSize) return new(0, newTotal);
        if (prepended && prevTotal > 0 && newTotal > prevTotal)
        {
            if (current.Start == 0) return new(0, Math.Min(newTotal, WindowSize));
            var shiftedStart = Math.Clamp(current.Start + (newTotal - prevTotal), 0, Math.Max(0, newTotal - WindowSize));
            return new(shiftedStart, Math.Min(newTotal, shiftedStart + WindowSize));
        }
        if (prevTotal <= 0 || current.End >= prevTotal) return Tail(newTotal);
        if (current.Start == 0 && newTotal > prevTotal) return new(0, Math.Min(newTotal, WindowSize));
        var start = Math.Clamp(current.Start, 0, Math.Max(0, newTotal - WindowSize));
        return new(start, Math.Min(newTotal, start + WindowSize));
    }

    public static int SpacerPx(int hiddenCount, double avgHeightPx)
    {
        if (hiddenCount <= 0) return 0;
        var avg = avgHeightPx is >= 24 and <= 600 ? avgHeightPx : DefaultRowHeightPx;
        return (int)Math.Round(hiddenCount * avg);
    }
}
