using System.Net;
using System.Net.Http.Json;
using GarageOS.Api.Contracts;
using GarageOS.Tests.Integration.TestSupport;
using Microsoft.EntityFrameworkCore;
using static GarageOS.Tests.Integration.Invoices.InvoiceTestSupport;

namespace GarageOS.Tests.Integration.Hardening;

/// <summary>Fix round (QA M2): <c>GET /api/v1/garage/profile</c> -- every garage role reads its
/// OWN garage's name/currency/timezone; anonymous callers get 401.</summary>
[Collection("Integration")]
public class GarageProfileApiTests(IntegrationTestFixture fixture)
{
    [Theory]
    [InlineData("owner")]
    [InlineData("manager")]
    [InlineData("advisor")]
    [InlineData("mechanic")]
    [InlineData("accountant")]
    public async Task EveryGarageRole_ReadsItsOwnGaragesProfile(string role)
    {
        var h = await GarageHarness.CreateAsync(fixture);
        await using (var db = h.Db())
        {
            var settings = await db.GarageSettings.SingleAsync();
            settings.Currency = "LBP";
            settings.Timezone = "Europe/Paris";
            settings.DiscountLimitPercent = 12.50m; // D6
            settings.EstimateApprovalThreshold = 750.00m;
            await db.SaveChangesAsync();
        }

        var response = await h.SendAsync(role, HttpMethod.Get, "/api/v1/garage/profile");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var profile = (await response.Content.ReadFromJsonAsync<GarageProfileDto>())!;
        Assert.Equal(new GarageProfileDto(h.GarageName, "LBP", "Europe/Paris", 12.50m, 750.00m), profile);
    }

    [Fact]
    public async Task TenantIsolation_EachGarageSeesOnlyItsOwnProfile()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var (otherGarage, _, otherToken) = await SecondGarageAsync(fixture);
        await using (var db = fixture.CreateAppDbContext(new FakeCurrentTenant { GarageId = otherGarage.Id }))
        {
            (await db.GarageSettings.SingleAsync()).Currency = "EUR";
            await db.SaveChangesAsync();
        }

        var mine = (await (await h.SendAsync("owner", HttpMethod.Get, "/api/v1/garage/profile"))
            .Content.ReadFromJsonAsync<GarageProfileDto>())!;
        var theirs = (await (await h.SendWithTokenAsync(otherToken, HttpMethod.Get, "/api/v1/garage/profile", null))
            .Content.ReadFromJsonAsync<GarageProfileDto>())!;

        Assert.Equal(h.GarageName, mine.Name);
        Assert.NotEqual("EUR", mine.Currency);
        Assert.Equal(otherGarage.Name, theirs.Name);
        Assert.Equal("EUR", theirs.Currency);
        Assert.NotEqual(mine.Name, theirs.Name);
    }

    [Fact]
    public async Task NoSettingsRow_FallsBackToTheDefaults()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        await using (var db = h.Db())
        {
            db.GarageSettings.Remove(await db.GarageSettings.SingleAsync());
            await db.SaveChangesAsync();
        }

        var profile = (await (await h.SendAsync("owner", HttpMethod.Get, "/api/v1/garage/profile"))
            .Content.ReadFromJsonAsync<GarageProfileDto>())!;

        Assert.Equal(("USD", "Asia/Beirut"), (profile.Currency, profile.Timezone));
        Assert.Equal((15.00m, 500.00m), (profile.DiscountLimitPercent, profile.EstimateApprovalThreshold)); // D6 defaults
    }

    [Fact]
    public async Task Anonymous_Is401()
    {
        using var client = fixture.CreateClient();

        var response = await client.GetAsync("/api/v1/garage/profile");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }
}
