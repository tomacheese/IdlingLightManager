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
    public void EffectiveIdle_NoDiscountedEvent_ReturnsSystemIdle()
    {
        var systemIdle = TimeSpan.FromSeconds(3);

        TimeSpan result = ActivityFilter.EffectiveIdle(Now, systemIdle, lastCountedTick: Now - 600_000, lastEmptyTick: 0, lastInjectedTick: 0, Tolerance);

        Assert.Equal(systemIdle, result);
    }

    [Theory]
    [InlineData(500_000L, 500_000L, 0L)] // empty report at the same tick as the counted event
    [InlineData(500_000L, 400_000L, 0L)] // empty report older than the counted event
    [InlineData(500_000L, 0L, 500_000L)] // injected event at the same tick as the counted event
    [InlineData(500_000L, 0L, 400_000L)] // injected event older than the counted event
    [InlineData(500_000L, 400_000L, 450_000L)] // both kinds older than the counted event
    public void EffectiveIdle_DiscountedEventsNotNewerThanCountedEvent_ReturnsSystemIdle(long lastCountedTick, long lastEmptyTick, long lastInjectedTick)
    {
        var systemIdle = TimeSpan.FromSeconds(2);

        TimeSpan result = ActivityFilter.EffectiveIdle(Now, systemIdle, lastCountedTick, lastEmptyTick, lastInjectedTick, Tolerance);

        Assert.Equal(systemIdle, result);
    }

    [Theory]
    [InlineData(2_000L, 0L)] // empty report only
    [InlineData(0L, 2_000L)] // injected event only
    public void EffectiveIdle_SystemClockResetBySingleDiscountedKind_ReturnsTimeSinceCountedEvent(long emptyAge, long injectedAge)
    {
        var systemIdle = TimeSpan.FromSeconds(2);

        TimeSpan result = ActivityFilter.EffectiveIdle(Now, systemIdle, lastCountedTick: Now - 600_000, lastEmptyTick: AgeToTick(emptyAge), lastInjectedTick: AgeToTick(injectedAge), Tolerance);

        Assert.Equal(TimeSpan.FromMinutes(10), result);
    }

    [Fact]
    public void EffectiveIdle_EmptyReportMoreThanToleranceAfterInjectedInput_ReturnsTimeSinceCountedEvent()
    {
        // Injected input 20 s ago, then an empty report 10 s ago that reset the system clock.
        var systemIdle = TimeSpan.FromSeconds(10);

        TimeSpan result = ActivityFilter.EffectiveIdle(Now, systemIdle, lastCountedTick: Now - 600_000, lastEmptyTick: Now - 10_000, lastInjectedTick: Now - 20_000, Tolerance);

        Assert.Equal(TimeSpan.FromMinutes(10), result);
    }

    [Fact]
    public void EffectiveIdle_EmptyReportWithinToleranceAfterInjectedInput_ReturnsTimeSinceCountedEvent()
    {
        var systemIdle = TimeSpan.FromSeconds(10);

        TimeSpan result = ActivityFilter.EffectiveIdle(Now, systemIdle, lastCountedTick: Now - 600_000, lastEmptyTick: Now - 10_000, lastInjectedTick: Now - 10_500, Tolerance);

        Assert.Equal(TimeSpan.FromMinutes(10), result);
    }

    [Fact]
    public void EffectiveIdle_InjectedInputAfterEmptyReport_ReturnsTimeSinceCountedEvent()
    {
        var systemIdle = TimeSpan.FromSeconds(5);

        TimeSpan result = ActivityFilter.EffectiveIdle(Now, systemIdle, lastCountedTick: Now - 600_000, lastEmptyTick: Now - 20_000, lastInjectedTick: Now - 5_000, Tolerance);

        Assert.Equal(TimeSpan.FromMinutes(10), result);
    }

    [Fact]
    public void EffectiveIdle_PhysicalInputAfterDiscountedEvents_ReturnsSystemIdle()
    {
        var systemIdle = TimeSpan.FromSeconds(1);

        // Empty report 10 s ago, injected 5 s ago, physical 1 s ago: the system clock was last reset by the physical event.
        TimeSpan result = ActivityFilter.EffectiveIdle(Now, systemIdle, lastCountedTick: Now - 1_000, lastEmptyTick: Now - 10_000, lastInjectedTick: Now - 5_000, Tolerance);

        Assert.Equal(systemIdle, result);
    }

    [Fact]
    public void EffectiveIdle_DiscountedEventRightAfterPhysicalInput_MeasuresFromPhysicalInput()
    {
        // Physical input 3 s ago, empty report 2.5 s ago: the physical input is not discounted retroactively.
        var systemIdle = TimeSpan.FromMilliseconds(2_500);

        TimeSpan result = ActivityFilter.EffectiveIdle(Now, systemIdle, lastCountedTick: Now - 3_000, lastEmptyTick: Now - 2_500, lastInjectedTick: 0, Tolerance);

        Assert.Equal(TimeSpan.FromSeconds(3), result);
    }

    [Fact]
    public void EffectiveIdle_SystemLastInputAtToleranceBoundary_StillAttributedToNewestDiscountedEvent()
    {
        var systemIdle = TimeSpan.FromSeconds(1);

        // System last input = Now - 1_000; newest discounted event + tolerance = (Now - 2_000) + 1_000 = Now - 1_000
        TimeSpan result = ActivityFilter.EffectiveIdle(Now, systemIdle, lastCountedTick: Now - 600_000, lastEmptyTick: Now - 2_500, lastInjectedTick: Now - 2_000, Tolerance);

        Assert.Equal(TimeSpan.FromMinutes(10), result);
    }

    [Fact]
    public void EffectiveIdle_SystemLastInputBeyondTolerance_ReturnsSystemIdle()
    {
        var systemIdle = TimeSpan.FromMilliseconds(999);

        // System last input = Now - 999, one millisecond beyond (Now - 2_000) + 1_000
        TimeSpan result = ActivityFilter.EffectiveIdle(Now, systemIdle, lastCountedTick: Now - 600_000, lastEmptyTick: Now - 2_500, lastInjectedTick: Now - 2_000, Tolerance);

        Assert.Equal(systemIdle, result);
    }

    [Fact]
    public void EffectiveIdle_TimeSinceCountedEventBelowSystemIdle_NeverBelowSystemIdle()
    {
        var systemIdle = TimeSpan.FromSeconds(30);

        // Attributed to the injected event, but the counted event is only 10 s old: the larger value wins.
        TimeSpan result = ActivityFilter.EffectiveIdle(Now, systemIdle, lastCountedTick: Now - 10_000, lastEmptyTick: 0, lastInjectedTick: Now - 9_000, Tolerance);

        Assert.Equal(systemIdle, result);
    }

    private static long AgeToTick(long age) => age == 0 ? 0 : Now - age;
}
