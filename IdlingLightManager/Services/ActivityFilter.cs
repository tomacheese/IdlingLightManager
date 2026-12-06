namespace IdlingLightManager.Services;

/// <summary>
/// Separates real user input from empty mouse reports, which some receivers emit while idle and which the system counts as input.
/// </summary>
internal static class ActivityFilter
{
    /// <summary>Raw mouse flag <c>MOUSE_MOVE_ABSOLUTE</c>: the movement values are coordinates, not deltas.</summary>
    internal const ushort MouseMoveAbsolute = 0x01;

    /// <summary>
    /// Maximum difference between the empty report time and the system last-input time for the two to count as the same event.
    /// </summary>
    internal static readonly TimeSpan AttributionTolerance = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Returns whether a raw mouse event carries no input: relative mode, no button or wheel flag and no movement.
    /// An absolute-mode event is never empty, because a zero coordinate says nothing about motion.
    /// </summary>
    /// <param name="usFlags">The <c>usFlags</c> of the raw mouse event.</param>
    /// <param name="usButtonFlags">The <c>usButtonFlags</c> of the raw mouse event (button down/up and wheel flags).</param>
    /// <param name="lastX">The <c>lLastX</c> of the raw mouse event.</param>
    /// <param name="lastY">The <c>lLastY</c> of the raw mouse event.</param>
    /// <returns><see langword="true"/> if the event is an empty report.</returns>
    internal static bool IsEmptyMouseReport(ushort usFlags, ushort usButtonFlags, int lastX, int lastY)
        => (usFlags & MouseMoveAbsolute) == 0 && usButtonFlags == 0 && lastX == 0 && lastY == 0;

    /// <summary>
    /// Computes the idle time with an idle-clock reset caused only by an empty mouse report discounted.
    /// Never smaller than <paramref name="systemIdle"/>, and equal to it whenever the attribution is unclear.
    /// </summary>
    /// <param name="nowTick">The current <see cref="Environment.TickCount64"/>.</param>
    /// <param name="systemIdle">The idle time reported by the system.</param>
    /// <param name="lastRealTick">Tick of the latest real input event seen by the tracker.</param>
    /// <param name="lastEmptyTick">Tick of the latest empty mouse report, or zero when none was seen.</param>
    /// <param name="tolerance">How far the system last-input time may differ from <paramref name="lastEmptyTick"/> to be attributed to it.</param>
    /// <returns>The effective idle time.</returns>
    internal static TimeSpan EffectiveIdle(long nowTick, TimeSpan systemIdle, long lastRealTick, long lastEmptyTick, TimeSpan tolerance)
    {
        if (lastEmptyTick <= lastRealTick)
            return systemIdle;

        var systemLastInputTick = nowTick - (long)systemIdle.TotalMilliseconds;
        if (systemLastInputTick > lastEmptyTick + (long)tolerance.TotalMilliseconds)
            return systemIdle;

        var sinceRealInput = TimeSpan.FromMilliseconds(nowTick - lastRealTick);
        return sinceRealInput > systemIdle ? sinceRealInput : systemIdle;
    }
}
