using System.Text.Json;
using AwesomeAssertions;
using v2rayN.Services;
using Xunit;

namespace v2rayN.Tests;

/// <summary>Password-free sign-in (POST /auth/email-code/start and /verify): request bodies.</summary>
public class ColituEmailCodeTests
{
    [Fact]
    public void Paths_MatchTheContract()
    {
        ColituEmailCode.StartPath.Should().Be("/auth/email-code/start");
        ColituEmailCode.VerifyPath.Should().Be("/auth/email-code/verify");
    }

    [Fact]
    public void StartBody_SendsTheAddressAndLanguage()
    {
        var body = ColituEmailCode.StartBody("  a@b.co ", "ru");
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(body));
        var root = doc.RootElement;
        root.GetProperty("email").GetString().Should().Be("a@b.co");
        root.GetProperty("locale").GetString().Should().Be("ru");
        body.Keys.Should().BeEquivalentTo(["email", "locale"]);
    }

    [Fact]
    public void VerifyBody_SendsCodeSourceAndInvite()
    {
        var body = ColituEmailCode.VerifyBody(" a@b.co ", " 123456 ", "tr", "https://colitu.com/r/k7m2qx9a");
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(body));
        var root = doc.RootElement;
        root.GetProperty("email").GetString().Should().Be("a@b.co");
        root.GetProperty("code").GetString().Should().Be("123456");
        root.GetProperty("locale").GetString().Should().Be("tr");
        root.GetProperty("source").GetString().Should().Be("app:windows");
        root.GetProperty("invite").GetString().Should().Be("K7M2QX9A");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("zz")]
    public void VerifyBody_OmitsAnEmptyInvite(string? invite)
    {
        var body = ColituEmailCode.VerifyBody("a@b.co", "123456", "en", invite);
        body.Should().NotContainKey("invite");
        body["source"].Should().Be("app:windows");
    }
}
