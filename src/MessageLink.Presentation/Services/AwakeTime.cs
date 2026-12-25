namespace MessageLink.Presentation.Services;

/// <summary>How long something has gone on while this PC was awake, told by looking at it again and again.</summary>
/// <remarks>The clock runs on while a PC sleeps, so a longer gap between two looks than any pass leaves is a sleep, and the time starts over.</remarks>
internal sealed class AwakeTime
{
    private static readonly TimeSpan Slept = TimeSpan.FromMinutes(2);
    private DateTimeOffset since, last;

    /// <summary>The time so far. Zero at the first look, after a sleep and once the clock has been set back.</summary>
    public TimeSpan Look(DateTimeOffset now)
    {
        if (now < last || now - last > Slept) since = now;
        last = now;
        return now - since;
    }

    public void Reset() => since = last = default;
}
