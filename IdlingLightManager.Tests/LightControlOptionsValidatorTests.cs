using IdlingLightManager.Models;
using Microsoft.Extensions.Options;

namespace IdlingLightManager.Tests;

public class LightControlOptionsValidatorTests
{
    private readonly LightControlOptionsValidator _validator = new();

    private static LightControlOptions Valid(string apiBaseUrl = "https://example.com/api/")
        => new() { ApiBaseUrl = new Uri(apiBaseUrl, UriKind.RelativeOrAbsolute), DeviceId = "device-1", ApiToken = "token-1" };

    [Theory]
    [InlineData("http://host/api/")]
    [InlineData("https://host/api/")]
    public void Validate_AbsoluteHttpUrl_Succeeds(string baseAddress)
        => Assert.True(_validator.Validate(null, Valid(baseAddress)).Succeeded);

    [Fact]
    public void Validate_HttpsUrlWithUserInfo_Succeeds()
        => Assert.True(_validator.Validate(null, Valid("https://user:pw@host/api/")).Succeeded);

    [Fact]
    public void Validate_ClassDefaultAboutBlank_FailsWithUrl()
    {
        ValidateOptionsResult result = _validator.Validate(null, new LightControlOptions { DeviceId = "device-1", ApiToken = "token-1" });

        Assert.Equal(
            ["LightControl:ApiBaseUrl は http または https の絶対 URL にしてください (現在の値: about:blank)"],
            result.Failures);
    }

    [Fact]
    public void Validate_NullApiBaseUrl_FailsWithoutThrowing()
    {
        ValidateOptionsResult result = _validator.Validate(null, new LightControlOptions { ApiBaseUrl = null!, DeviceId = "device-1", ApiToken = "token-1" });

        Assert.Equal(
            ["LightControl:ApiBaseUrl は http または https の絶対 URL にしてください (現在の値: (未設定))"],
            result.Failures);
    }

    [Fact]
    public void Validate_RelativeUrl_FailsWithUrl()
    {
        ValidateOptionsResult result = _validator.Validate(null, Valid("api/"));

        Assert.Equal(
            ["LightControl:ApiBaseUrl は http または https の絶対 URL にしてください (現在の値: api/)"],
            result.Failures);
    }

    [Fact]
    public void Validate_NonHttpScheme_FailsWithoutUserInfo()
    {
        ValidateOptionsResult result = _validator.Validate(null, Valid("ftp://user:pw@host/"));

        Assert.Equal(
            ["LightControl:ApiBaseUrl は http または https の絶対 URL にしてください (現在の値: ftp://host/)"],
            result.Failures);
    }

    [Fact]
    public void Validate_MissingCredentials_FailsWithoutValues()
    {
        ValidateOptionsResult result = _validator.Validate(null, new LightControlOptions { ApiBaseUrl = new Uri("https://host/api/") });

        Assert.Equal(
            [
                "LightControl:DeviceId が未設定です",
                "LightControl:ApiToken が未設定です",
            ],
            result.Failures);
    }
}
