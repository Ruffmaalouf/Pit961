using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using GarageOS.Api.Contracts;
using GarageOS.Tests.Integration.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;

namespace GarageOS.Tests.Integration.Auth;

/// <summary>Auth behaviours that had no direct test: refresh-cookie attributes, lockout
/// expiry, expired/deactivated-user refresh, and the JWT "alg: none" downgrade.</summary>
[Collection("Integration")]
public class AuthHardeningGapTests(IntegrationTestFixture fixture)
{
    private const string CookieName = "garageos_refresh_token";

    private async Task<(HttpClient Client, GarageOS.Domain.Entities.User User, string Cookie)> LoginAsync()
    {
        await fixture.ResetDatabaseAsync();
        var (_, _, user) = await AuthTestFixtures.SeedActiveUserAsync(fixture);
        var client = fixture.CreateClient();
        var response = await client.PostAsJsonAsync("/api/v1/auth/login",
            new LoginRequest(user.Email, AuthTestFixtures.DefaultPassword));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (client, user, CookieTestHelpers.ExtractCookieValue(response, CookieName)!);
    }

    private static Task<HttpResponseMessage> RefreshAsync(HttpClient client, string cookie)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/refresh");
        request.Headers.Add("Cookie", cookie);
        return client.SendAsync(request);
    }

    // ---- Cookie attributes -----------------------------------------------------------

    [Fact]
    public async Task Login_SetsRefreshCookie_WithHttpOnly_Secure_SameSiteLax_ScopedPath_AndExpiry()
    {
        await fixture.ResetDatabaseAsync();
        var (_, _, user) = await AuthTestFixtures.SeedActiveUserAsync(fixture);
        var client = fixture.CreateClient();

        var response = await client.PostAsJsonAsync("/api/v1/auth/login",
            new LoginRequest(user.Email, AuthTestFixtures.DefaultPassword));

        Assert.True(response.Headers.TryGetValues("Set-Cookie", out var headers));
        var setCookie = Assert.Single(headers!, h => h.StartsWith(CookieName + "=", StringComparison.Ordinal));
        var attributes = setCookie.Split(';').Select(a => a.Trim()).Skip(1).ToList();
        Assert.Contains(attributes, a => a.Equals("httponly", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(attributes, a => a.Equals("secure", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(attributes, a => a.Equals("samesite=lax", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(attributes, a => a.Equals("path=/api/v1/auth", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(attributes, a => a.StartsWith("expires=", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(attributes, a => a.StartsWith("domain=", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Refresh_RotatedCookie_KeepsTheSameHardenedAttributes()
    {
        var (client, _, cookie) = await LoginAsync();

        var response = await RefreshAsync(client, cookie);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var setCookie = Assert.Single(response.Headers.GetValues("Set-Cookie"), h => h.StartsWith(CookieName + "=", StringComparison.Ordinal));
        var lower = setCookie.ToLowerInvariant();
        Assert.Contains("httponly", lower);
        Assert.Contains("secure", lower);
        Assert.Contains("samesite=lax", lower);
        Assert.Contains("path=/api/v1/auth", lower);
    }

    // ---- Lockout expiry --------------------------------------------------------------

    [Fact]
    public async Task Login_AfterLockoutExpires_CorrectPasswordSucceeds_AndCountersReset()
    {
        await fixture.ResetDatabaseAsync();
        var (_, _, user) = await AuthTestFixtures.SeedActiveUserAsync(fixture);
        var client = fixture.CreateClient();
        await SetLockoutAsync(user.Id, failedAttempts: 5, lockoutEnd: DateTimeOffset.UtcNow.AddMinutes(10));

        var whileLocked = await client.PostAsJsonAsync("/api/v1/auth/login",
            new LoginRequest(user.Email, AuthTestFixtures.DefaultPassword));
        Assert.Equal(HttpStatusCode.Unauthorized, whileLocked.StatusCode);

        // Time passes: force the lockout end into the past in the database.
        await SetLockoutAsync(user.Id, failedAttempts: 5, lockoutEnd: DateTimeOffset.UtcNow.AddSeconds(-1));
        var afterExpiry = await client.PostAsJsonAsync("/api/v1/auth/login",
            new LoginRequest(user.Email, AuthTestFixtures.DefaultPassword));

        Assert.Equal(HttpStatusCode.OK, afterExpiry.StatusCode);
        await using var db = fixture.CreateAppDbContext(new FakeCurrentTenant());
        var row = await db.Users.IgnoreQueryFilters().SingleAsync(u => u.Id == user.Id);
        Assert.Equal(0, row.FailedLoginAttempts);
        Assert.Null(row.LockoutEndAt);
    }

    private async Task SetLockoutAsync(Guid userId, int failedAttempts, DateTimeOffset lockoutEnd)
    {
        await using var db = fixture.CreateAppDbContext(new FakeCurrentTenant());
        var row = await db.Users.IgnoreQueryFilters().SingleAsync(u => u.Id == userId);
        row.FailedLoginAttempts = failedAttempts;
        row.LockoutEndAt = lockoutEnd;
        await db.SaveChangesAsync();
    }

    // ---- Refresh edge cases ----------------------------------------------------------

    [Fact]
    public async Task Refresh_ExpiredToken_Returns401_AndIssuesNothing()
    {
        var (client, user, cookie) = await LoginAsync();
        await using (var db = fixture.CreateAppDbContext(new FakeCurrentTenant()))
        {
            var token = await db.RefreshTokens.SingleAsync(rt => rt.UserId == user.Id);
            token.ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1);
            await db.SaveChangesAsync();
        }

        var response = await RefreshAsync(client, cookie);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        await using var verify = fixture.CreateAppDbContext(new FakeCurrentTenant());
        Assert.Equal(1, await verify.RefreshTokens.CountAsync(rt => rt.UserId == user.Id)); // no replacement was minted
    }

    [Fact]
    public async Task Refresh_ForDeactivatedUser_Returns401_AndLeavesNoActiveSession()
    {
        var (client, user, cookie) = await LoginAsync();
        await using (var db = fixture.CreateAppDbContext(new FakeCurrentTenant()))
        {
            var row = await db.Users.IgnoreQueryFilters().SingleAsync(u => u.Id == user.Id);
            row.IsActive = false;
            await db.SaveChangesAsync();
        }

        var response = await RefreshAsync(client, cookie);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        await using var verify = fixture.CreateAppDbContext(new FakeCurrentTenant());
        Assert.Equal(0, await verify.RefreshTokens.CountAsync(rt => rt.UserId == user.Id && rt.RevokedAt == null));
    }

    // ---- JWT alg:none ----------------------------------------------------------------

    private static string Segment(object json) => Base64UrlEncoder.Encode(JsonSerializer.SerializeToUtf8Bytes(json));

    private async Task<HttpStatusCode> CallMeAsync(string token)
    {
        var client = fixture.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/auth/me");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return (await client.SendAsync(request)).StatusCode;
    }

    [Theory]
    [InlineData("none")]
    [InlineData("None")]
    [InlineData("NONE")]
    public async Task Me_UnsignedTokenWithAlgNone_Returns401_EvenWithValidIssuerAudienceAndClaims(string alg)
    {
        await fixture.ResetDatabaseAsync();
        var (_, garage, user) = await AuthTestFixtures.SeedActiveUserAsync(fixture);
        var now = DateTimeOffset.UtcNow;
        var header = Segment(new { alg, typ = "JWT" });
        var payload = Segment(new Dictionary<string, object>
        {
            ["sub"] = user.Id.ToString(),
            ["garage_id"] = garage.Id.ToString(),
            ["role"] = "owner",
            ["jti"] = Guid.NewGuid().ToString(),
            ["iss"] = "garageos-tests",
            ["aud"] = "garageos-tests-audience",
            ["nbf"] = now.AddMinutes(-1).ToUnixTimeSeconds(),
            ["exp"] = now.AddMinutes(15).ToUnixTimeSeconds(),
        });

        var status = await CallMeAsync($"{header}.{payload}.");

        Assert.Equal(HttpStatusCode.Unauthorized, status);
    }

    [Fact]
    public async Task Me_RealTokenWithHeaderSwappedToAlgNone_Returns401()
    {
        await fixture.ResetDatabaseAsync();
        var (_, _, user) = await AuthTestFixtures.SeedActiveUserAsync(fixture);
        var real = TestJwtTokenFactory.CreateGarageTenantToken(
            fixture.Services.GetRequiredService<GarageOS.Application.Abstractions.ITokenService>(), user);
        var parts = real.Split('.');
        var noneHeader = Segment(new { alg = "none", typ = "JWT" });

        // Valid payload and the genuine signature, but the header now claims no signature algorithm.
        var status = await CallMeAsync($"{noneHeader}.{parts[1]}.{parts[2]}");

        Assert.Equal(HttpStatusCode.Unauthorized, status);
    }
}
