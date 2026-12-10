using IdlingLightManager.Services;

namespace IdlingLightManager.Tests;

public class CooldownTests
{
    private static readonly TimeSpan Cooldown = TimeSpan.FromSeconds(60);

    [Fact]
    public void HasNewInputAfterCooldown_LightNotOff_IsTrue()
        => Assert.True(ActivityFilter.HasNewInputAfterCooldown(null, Cooldown, 1_000_000, TimeSpan.FromSeconds(500)));

    [Fact]
    public void HasNewInputAfterCooldown_InputExactlyAtCooldownEnd_IsFalse() =>
        // Light off at 100_000, cooldown ends at 160_000, last input at 160_000 (now 200_000, idle 40 s)
        Assert.False(ActivityFilter.HasNewInputAfterCooldown(100_000, Cooldown, 200_000, TimeSpan.FromSeconds(40)));

    [Fact]
    public void HasNewInputAfterCooldown_InputOneMillisecondAfterCooldownEnd_IsTrue() => Assert.True(ActivityFilter.HasNewInputAfterCooldown(100_000, Cooldown, 200_000, TimeSpan.FromMilliseconds(39_999)));

    [Fact]
    public void HasNewInputAfterCooldown_InputDuringCooldown_IsFalse() => Assert.False(ActivityFilter.HasNewInputAfterCooldown(100_000, Cooldown, 130_000, TimeSpan.FromSeconds(1)));

    [Fact]
    public void HasNewInputAfterCooldown_ZeroCooldownInputOlderThanOff_IsFalse() => Assert.False(ActivityFilter.HasNewInputAfterCooldown(100_000, TimeSpan.Zero, 150_000, TimeSpan.FromSeconds(60)));

    [Fact]
    public void HasNewInputAfterCooldown_ZeroCooldownInputNewerThanOff_IsTrue() => Assert.True(ActivityFilter.HasNewInputAfterCooldown(100_000, TimeSpan.Zero, 150_000, TimeSpan.FromSeconds(10)));

    [Fact]
    public void HasNewInputAfterCooldown_IdleLongerThanUptime_DoesNotThrowAndIsFalse() => Assert.False(ActivityFilter.HasNewInputAfterCooldown(100_000, Cooldown, 150_000, TimeSpan.FromDays(30)));
}
