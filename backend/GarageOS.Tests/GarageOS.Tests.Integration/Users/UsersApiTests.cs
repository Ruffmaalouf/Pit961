using System.Net;
using System.Net.Http.Json;
using GarageOS.Api.Contracts;
using GarageOS.Domain.Entities;
using GarageOS.Tests.Integration.TestSupport;

namespace GarageOS.Tests.Integration.Users;

/// <summary>P2-WP10 rider: GET /api/v1/users/mechanics -- active mechanics of the caller's
/// garage only, ordered by name, for every garage role; 401 without a token.</summary>
[Collection("Integration")]
public class UsersApiTests(IntegrationTestFixture fixture)
{
    private async Task<User> SeedUserAsync(Guid garageId, string role, string name, bool isActive = true)
    {
        await using var db = fixture.CreateAppDbContext(new FakeCurrentTenant { GarageId = garageId });
        var user = new User
        {
            GarageId = garageId,
            Email = $"user+{Guid.NewGuid():N}@example.test",
            PasswordHash = "test-only-not-a-real-hash",
            Name = name,
            Role = role,
            IsActive = isActive,
        };
        db.Users.Add(user);
        await db.SaveChangesAsync();
        return user;
    }

    [Fact]
    public async Task Mechanics_ReturnsOnlyActiveMechanicsOfOwnGarage_OrderedByName()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var zed = await SeedUserAsync(h.GarageId, "mechanic", "Zed Mechanic");
        var amy = await SeedUserAsync(h.GarageId, "mechanic", "Amy Mechanic");
        await SeedUserAsync(h.GarageId, "mechanic", "Inactive Mechanic", isActive: false);
        await SeedUserAsync(h.GarageId, "advisor", "Some Advisor");
        await SeedUserAsync(h.GarageId, "manager", "Some Manager");
        var (_, otherGarage, _) = await AuthTestFixtures.SeedActiveUserAsync(fixture, role: "owner", garageName: "Other");
        await SeedUserAsync(otherGarage.Id, "mechanic", "Bob Other Garage");

        var response = await h.SendAsync("owner", HttpMethod.Get, "/api/v1/users/mechanics");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var mechanics = await response.Content.ReadFromJsonAsync<List<MechanicDto>>();
        Assert.Equal(new[] { (amy.Id, "Amy Mechanic"), (zed.Id, "Zed Mechanic") },
            mechanics!.Select(m => (m.Id, m.Name)).ToArray());
    }

    [Theory]
    [InlineData("owner")]
    [InlineData("manager")]
    [InlineData("advisor")]
    [InlineData("accountant")]
    [InlineData("mechanic")]
    public async Task Mechanics_IsAvailableToEveryGarageRole(string role)
    {
        var h = await GarageHarness.CreateAsync(fixture);

        var response = await h.SendAsync(role, HttpMethod.Get, "/api/v1/users/mechanics");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var mechanics = await response.Content.ReadFromJsonAsync<List<MechanicDto>>();
        // Only the caller's own seeded user can be a mechanic here (the owner is not).
        var expected = role == "mechanic" ? new[] { await h.UserIdAsync("mechanic") } : Array.Empty<Guid>();
        Assert.Equal(expected, mechanics!.Select(m => m.Id).ToArray());
    }

    [Fact]
    public async Task Mechanics_ResponseUsesCamelCaseIdAndNameOnly()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        await SeedUserAsync(h.GarageId, "mechanic", "Amy Mechanic");

        var body = await (await h.SendAsync("owner", HttpMethod.Get, "/api/v1/users/mechanics")).Content.ReadAsStringAsync();

        using var doc = System.Text.Json.JsonDocument.Parse(body);
        var item = Assert.Single(doc.RootElement.EnumerateArray());
        Assert.Equal(new[] { "id", "name" }, item.EnumerateObject().Select(p => p.Name).ToArray());
    }

    [Fact]
    public async Task Mechanics_WithoutToken_Is401()
    {
        await fixture.ResetDatabaseAsync();
        using var client = fixture.CreateClient();

        var response = await client.GetAsync("/api/v1/users/mechanics");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }
}
