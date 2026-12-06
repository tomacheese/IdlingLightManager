using IdlingLightManager.Services;

namespace IdlingLightManager.Tests;

public class ActivityFilterTests
{
    private const long Now = 1_000_000;

    private static readonly TimeSpan Tolerance = TimeSpan.FromSeconds(1);

    [Fact]
    public void IsEmptyMouseReport_NoFlagsNoMovement_IsEmpty()
        => Assert.True(ActivityFilter.IsEmptyMouseReport(0, 0, 0, 0));

    [Theory]
    [InlineData((ushort)0x0001)] // RI_MOUSE_LEFT_BUTTON_DOWN
    [InlineData((ushort)0x0002)] // RI_MOUSE_LEFT_BUTTON_UP
    [InlineData((ushort)0x0400)] // RI_MOUSE_WHEEL
    public void IsEmptyMouseReport_ButtonOrWheelFlag_IsNotEmpty(ushort buttonFlags)
        => Assert.False(ActivityFilter.IsEmptyMouseReport(0, buttonFlags, 0, 0));

    [Theory]
    [InlineData(1, 0)]
    [InlineData(-1, 0)]
    [InlineData(0, 1)]
    [InlineData(0, -1)]
    public void IsEmptyMouseReport_Movement_IsNotEmpty(int x, int y)
        => Assert.False(ActivityFilter.IsEmptyMouseReport(0, 0, x, y));

    [Fact]
    public void IsEmptyMouseReport_AbsoluteModeAtOrigin_IsNotEmpty()
        => Assert.False(ActivityFilter.IsEmptyMouseReport(ActivityFilter.MouseMoveAbsolute, 0, 0, 0));

    [Fact]
    public void EffectiveIdle_NoEmptyReport_ReturnsSystemIdle()
    {
        var systemIdle = TimeSpan.FromSeconds(3);

        TimeSpan result = ActivityFilter.EffectiveIdle(Now, systemIdle, lastRealTick: Now - 3_000, lastEmptyTick: 0, Tolerance);

        Assert.Equal(systemIdle, result);
    }

    [Theory]
    [InlineData(500_000L, 500_000L)] // empty report at the same tick as the real event
    [InlineData(500_000L, 400_000L)] // empty report older than the real event
    public void EffectiveIdle_EmptyReportNotNewerThanRealEvent_ReturnsSystemIdle(long lastRealTick, long lastEmptyTick)
    {
        var systemIdle = TimeSpan.FromSeconds(2);

        TimeSpan result = ActivityFilter.EffectiveIdle(Now, systemIdle, lastRealTick, lastEmptyTick, Tolerance);

        Assert.Equal(systemIdle, result);
    }

    [Fact]
    public void EffectiveIdle_SystemClockResetByEmptyReport_ReturnsTimeSinceRealEvent()
    {
        var systemIdle = TimeSpan.FromSeconds(2);

        TimeSpan result = ActivityFilter.EffectiveIdle(Now, systemIdle, lastRealTick: Now - 600_000, lastEmptyTick: Now - 2_000, Tolerance);

        Assert.Equal(TimeSpan.FromMinutes(10), result);
    }

    [Fact]
    public void EffectiveIdle_SystemLastInputAtToleranceBoundary_StillAttributedToEmptyReport()
    {
        var systemIdle = TimeSpan.FromSeconds(1);

        // System last input = Now - 1_000; empty report + tolerance = (Now - 2_000) + 1_000 = Now - 1_000
        TimeSpan result = ActivityFilter.EffectiveIdle(Now, systemIdle, lastRealTick: Now - 600_000, lastEmptyTick: Now - 2_000, Tolerance);

        Assert.Equal(TimeSpan.FromMinutes(10), result);
    }

    [Fact]
    public void EffectiveIdle_SystemLastInputBeyondTolerance_ReturnsSystemIdle()
    {
        var systemIdle = TimeSpan.FromMilliseconds(999);

        // System last input = Now - 999, one millisecond beyond (Now - 2_000) + 1_000
        TimeSpan result = ActivityFilter.EffectiveIdle(Now, systemIdle, lastRealTick: Now - 600_000, lastEmptyTick: Now - 2_000, Tolerance);

        Assert.Equal(systemIdle, result);
    }

    [Fact]
    public void EffectiveIdle_RealEventNewerThanSystemIdle_NeverBelowSystemIdle()
    {
        var systemIdle = TimeSpan.FromSeconds(30);

        // Real event 10 s ago, empty report 30 s ago is older than it, so the attribution step is skipped
        TimeSpan skipped = ActivityFilter.EffectiveIdle(Now, systemIdle, lastRealTick: Now - 10_000, lastEmptyTick: Now - 30_000, Tolerance);
        Assert.Equal(systemIdle, skipped);

        // Attributed case where time since the real event is below the system idle time: the larger value wins
        TimeSpan attributed = ActivityFilter.EffectiveIdle(Now, systemIdle, lastRealTick: Now - 10_000, lastEmptyTick: Now - 30_000 + 1, Tolerance);
        Assert.Equal(systemIdle, attributed);
    }
}
