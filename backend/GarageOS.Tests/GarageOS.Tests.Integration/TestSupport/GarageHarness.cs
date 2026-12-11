using System.Net.Http.Headers;
using System.Net.Http.Json;
using GarageOS.Application.Abstractions;
using GarageOS.Domain.Entities;
using GarageOS.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace GarageOS.Tests.Integration.TestSupport;

/// <summary>
/// One freshly-seeded garage plus on-demand users of any role inside THAT garage (so a
/// "mechanic is denied" test is never conflated with a cross-tenant one), with bearer tokens
/// minted through the real ITokenService, and small request/DB helpers shared by the
/// role-gating / validation / integrity suites.
/// </summary>
public sealed class GarageHarness
{
    private readonly IntegrationTestFixture _fixture;
    private readonly Dictionary<string, (string Token, User User)> _users = new();

    public Guid GarageId { get; }
    public string GarageName { get; }
    public HttpClient Client { get; }

    private GarageHarness(IntegrationTestFixture fixture, Guid garageId, string garageName, User owner)
    {
        _fixture = fixture;
        GarageId = garageId;
        GarageName = garageName;
        Client = fixture.CreateClient();
        _users["owner"] = (MintToken(owner), owner);
    }

    public static async Task<GarageHarness> CreateAsync(IntegrationTestFixture fixture)
    {
        await fixture.ResetDatabaseAsync();
        var (_, garage, owner) = await AuthTestFixtures.SeedActiveUserAsync(fixture, role: "owner");
        return new GarageHarness(fixture, garage.Id, garage.Name, owner);
    }

    private string MintToken(User user) =>
        TestJwtTokenFactory.CreateGarageTenantToken(
            _fixture.Services.GetRequiredService<ITokenService>(), user, GarageName);

    /// <summary>Token for a user of <paramref name="role"/> in this garage (seeded once, then reused).</summary>
    public async Task<string> TokenAsync(string role) => (await UserAsync(role)).Token;

    public async Task<Guid> UserIdAsync(string role) => (await UserAsync(role)).User.Id;

    private async Task<(string Token, User User)> UserAsync(string role)
    {
        if (!_users.TryGetValue(role, out var entry))
        {
            var user = await ResourceSeedHelpers.SeedUserAsync(_fixture, GarageId, role);
            entry = (MintToken(user), user);
            _users[role] = entry;
        }
        return entry;
    }

    public async Task<HttpResponseMessage> SendAsync(string role, HttpMethod method, string url, object? body = null)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await TokenAsync(role));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }
        return await Client.SendAsync(request);
    }

    public Task<HttpResponseMessage> SendWithTokenAsync(string token, HttpMethod method, string url, HttpContent? content)
    {
        var request = new HttpRequestMessage(method, url) { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return Client.SendAsync(request);
    }

    public AppDbContext Db() => _fixture.CreateAppDbContext(new FakeCurrentTenant { GarageId = GarageId });

    public async Task<Customer> SeedCustomerAsync() => await ResourceSeedHelpers.SeedCustomerAsync(_fixture, GarageId);

    public async Task<Vehicle> SeedVehicleAsync(Guid customerId) =>
        await ResourceSeedHelpers.SeedVehicleAsync(_fixture, GarageId, customerId);

    public async Task<Job> SeedJobAsync(string status = "checked_in") =>
        await ResourceSeedHelpers.SeedJobAsync(_fixture, GarageId, status);

    /// <summary>D3: makes the harness's <paramref name="role"/> user (normally "mechanic") the
    /// job's primary mechanic, so a mechanic-scoped read/action on the job is allowed.</summary>
    public async Task AssignPrimaryMechanicAsync(Guid jobId, string role = "mechanic")
    {
        var userId = await UserIdAsync(role);
        await using var db = Db();
        (await db.Jobs.SingleAsync(j => j.Id == jobId)).PrimaryMechanicId = userId;
        await db.SaveChangesAsync();
    }

    /// <summary>Seeds an estimate straight into the DB with the given status (tests only --
    /// production code has no such path).</summary>
    public async Task<Estimate> SeedEstimateAsync(
        Guid jobId, string status, decimal subtotal = 100m, Guid? createdBy = null, int revision = 1)
    {
        await using var db = Db();
        var estimate = new Estimate
        {
            GarageId = GarageId,
            JobId = jobId,
            Status = status,
            Subtotal = subtotal,
            Total = subtotal,
            RevisionNumber = revision,
            CreatedBy = createdBy,
        };
        db.Estimates.Add(estimate);
        await db.SaveChangesAsync();
        return estimate;
    }
}

public static class ProblemAssert
{
    /// <summary>Reads the ProblemDetails `title` of a response body.</summary>
    public static async Task<string?> TitleAsync(HttpResponseMessage response)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.TryGetProperty("title", out var title) ? title.GetString() : null;
    }
}
