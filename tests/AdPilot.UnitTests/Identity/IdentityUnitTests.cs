using System.Text;
using System.Text.Json;
using AdPilot.Application.Identity;
using AdPilot.Domain;
using AdPilot.Infrastructure.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace AdPilot.UnitTests.Identity;

public sealed class IdentityUnitTests
{
    private static AuthOptions Options() => new()
    {
        Issuer = "adpilot",
        Audience = "adpilot-api",
        SigningKey = "unit-test-signing-key-0123456789abcdef0123456789",
        AccessTokenMinutes = 15,
        RefreshTokenDays = 7,
    };

    [Theory]
    [InlineData("weak", false)]
    [InlineData("alllowercase1", false)]
    [InlineData("ALLUPPERCASE1", false)]
    [InlineData("NoDigitsHere!", false)]
    [InlineData("Str0ng!passw0rd", true)]
    public void Password_policy_is_pinned(string password, bool valid)
    {
        var result = new RegisterRequestValidator().Validate(
            new RegisterRequest("a@example.com", password, "A"));
        Assert.Equal(valid, result.IsValid);
    }

    [Fact]
    public void Create_organization_validator_pins_currency_and_sensitivity()
    {
        var validator = new CreateOrganizationRequestValidator();
        Assert.True(validator.Validate(
            new CreateOrganizationRequest("Acme", "INR", null)).IsValid);
        Assert.False(validator.Validate(
            new CreateOrganizationRequest("Acme", "RUPEE", null)).IsValid);
        Assert.False(validator.Validate(
            new CreateOrganizationRequest("Acme", "INR", "Extreme")).IsValid);
        Assert.False(validator.Validate(
            new CreateOrganizationRequest("", "INR", null)).IsValid);
    }

    [Fact]
    public void Framework_hasher_hashes_and_verifies()
    {
        var hasher = new FrameworkPasswordHasher();
        var hash = hasher.Hash("Str0ng!passw0rd");
        Assert.NotEqual("Str0ng!passw0rd", hash);
        Assert.Equal(PasswordVerification.Success,
            hasher.Verify(hash, "Str0ng!passw0rd"));
        Assert.Equal(PasswordVerification.Failed,
            hasher.Verify(hash, "Wr0ng!passw0rd"));
        Assert.Equal(PasswordVerification.Failed,
            hasher.Verify("not-a-real-hash", "Str0ng!passw0rd"));
        // Dummy hash is a real verifiable hash (timing path), not a stub.
        Assert.Equal(PasswordVerification.Failed,
            hasher.Verify(hasher.DummyHash, "Str0ng!passw0rd"));
    }

    [Fact]
    public void Token_service_mints_claims_and_refresh_tokens()
    {
        var service = new JwtTokenService(Options(), TimeProvider.System);
        var user = new AppUser { Id = Guid.NewGuid(), Email = "a@example.com" };
        var orgId = Guid.NewGuid();

        var withOrg = Decode(service.MintAccessToken(
            user, new MembershipInfo(orgId, "Acme", Role.Admin, DateTime.UtcNow)));
        Assert.Equal(user.Id.ToString(), withOrg.GetProperty("sub").GetString());
        Assert.Equal(orgId.ToString(), withOrg.GetProperty("org_id").GetString());
        Assert.Equal("Admin", withOrg.GetProperty("role").GetString());
        Assert.Equal(900, service.AccessTokenLifetimeSeconds);

        var withoutOrg = Decode(service.MintAccessToken(user, null));
        Assert.False(withoutOrg.TryGetProperty("org_id", out _));
        Assert.False(withoutOrg.TryGetProperty("role", out _));

        var (plain, hash) = service.GenerateRefreshToken();
        Assert.Equal(43, plain.Length); // 256-bit base64url, unpadded
        Assert.Equal(hash, service.HashRefreshToken(plain));
        Assert.NotEqual(plain, hash);
        Assert.Equal(TimeSpan.FromDays(7), service.RefreshTokenLifetime);
    }

    [Fact]
    public void Signing_key_fail_fast_outside_development()
    {
        var emptyConfig = new ConfigurationBuilder().Build();
        Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddAdPilotIdentity(emptyConfig, isDevelopment: false));

        var shortKeyConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Auth:SigningKey"] = "too-short",
            })
            .Build();
        Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddAdPilotIdentity(shortKeyConfig, isDevelopment: false));

        // Development: ephemeral key generated, no committed secret needed.
        var devOptions = new ServiceCollection()
            .AddAdPilotIdentity(emptyConfig, isDevelopment: true);
        Assert.True(devOptions.SigningKey.Length >= 32);
    }

    private static JsonElement Decode(string jwt)
    {
        var payload = jwt.Split('.')[1];
        return JsonDocument.Parse(
            Encoding.UTF8.GetString(Base64UrlEncoder.DecodeBytes(payload))).RootElement;
    }
}
