using IdlingLightManager.Models;
using Microsoft.Extensions.Options;

namespace IdlingLightManager.Tests;

public class IdleDetectionOptionsValidatorTests
{
    private readonly IdleDetectionOptionsValidator _validator = new();

    [Fact]
    public void Validate_Defaults_Succeeds()
        => Assert.True(_validator.Validate(null, new IdleDetectionOptions()).Succeeded);

    [Fact]
    public void Validate_LowerBoundaries_Succeeds()
    {
        var options = new IdleDetectionOptions
        {
            ThresholdSeconds = 1,
            CheckIntervalSeconds = 1,
            SlowCheckIntervalSeconds = 1,
            PeriodicResendIntervalMinutes = 0,
            CooldownSeconds = 0,
            RetryIntervalSeconds = 1,
        };

        Assert.True(_validator.Validate(null, options).Succeeded);
    }

    [Fact]
    public void Validate_UpperBoundaries_Succeeds()
    {
        var options = new IdleDetectionOptions
        {
            ThresholdSeconds = 86400,
            CheckIntervalSeconds = 86400,
            SlowCheckIntervalSeconds = 86400,
            PeriodicResendIntervalMinutes = 10080,
            CooldownSeconds = 86400,
            RetryIntervalSeconds = 86400,
        };

        Assert.True(_validator.Validate(null, options).Succeeded);
    }

    [Theory]
    [InlineData("ThresholdSeconds", 0, 1, 86400)]
    [InlineData("ThresholdSeconds", -5, 1, 86400)]
    [InlineData("ThresholdSeconds", 86401, 1, 86400)]
    [InlineData("CheckIntervalSeconds", 0, 1, 86400)]
    [InlineData("CheckIntervalSeconds", 86401, 1, 86400)]
    [InlineData("SlowCheckIntervalSeconds", 0, 1, 86400)]
    [InlineData("SlowCheckIntervalSeconds", 86401, 1, 86400)]
    [InlineData("RetryIntervalSeconds", 0, 1, 86400)]
    [InlineData("RetryIntervalSeconds", 86401, 1, 86400)]
    [InlineData("CooldownSeconds", -1, 0, 86400)]
    [InlineData("CooldownSeconds", 86401, 0, 86400)]
    [InlineData("PeriodicResendIntervalMinutes", -1, 0, 10080)]
    [InlineData("PeriodicResendIntervalMinutes", 100000000, 0, 10080)]
    public void Validate_OutOfRange_FailsWithOptionAndValue(string option, int value, int min, int max)
    {
        IdleDetectionOptions options = option switch
        {
            "ThresholdSeconds" => new() { ThresholdSeconds = value },
            "CheckIntervalSeconds" => new() { CheckIntervalSeconds = value },
            "SlowCheckIntervalSeconds" => new() { SlowCheckIntervalSeconds = value },
            "RetryIntervalSeconds" => new() { RetryIntervalSeconds = value },
            "CooldownSeconds" => new() { CooldownSeconds = value },
            "PeriodicResendIntervalMinutes" => new() { PeriodicResendIntervalMinutes = value },
            _ => throw new ArgumentOutOfRangeException(nameof(option), option, "Unknown option."),
        };

        ValidateOptionsResult result = _validator.Validate(null, options);

        Assert.True(result.Failed);
        Assert.Equal(
            [$"IdleDetection:{option} は {min} 以上 {max} 以下にしてください (現在の値: {value})"],
            result.Failures);
    }

    [Fact]
    public void Validate_UndefinedPeriodicResendMode_FailsWithValue()
    {
        ValidateOptionsResult result = _validator.Validate(null, new IdleDetectionOptions { PeriodicResendMode = (PeriodicResendMode)99 });

        Assert.True(result.Failed);
        Assert.Equal(
            ["IdleDetection:PeriodicResendMode は定義済みの名前にしてください (現在の値: 99)"],
            result.Failures);
    }

    [Fact]
    public void Validate_MultipleInvalidValues_ReportsEveryFailure()
    {
        var options = new IdleDetectionOptions { ThresholdSeconds = 0, CheckIntervalSeconds = 0, CooldownSeconds = -1 };

        ValidateOptionsResult result = _validator.Validate(null, options);

        Assert.Equal(
            [
                "IdleDetection:ThresholdSeconds は 1 以上 86400 以下にしてください (現在の値: 0)",
                "IdleDetection:CheckIntervalSeconds は 1 以上 86400 以下にしてください (現在の値: 0)",
                "IdleDetection:CooldownSeconds は 0 以上 86400 以下にしてください (現在の値: -1)",
            ],
            result.Failures);
    }
}
