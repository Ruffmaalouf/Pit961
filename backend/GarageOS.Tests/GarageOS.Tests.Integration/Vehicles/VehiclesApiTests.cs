using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using GarageOS.Api.Contracts;
using GarageOS.Application.Abstractions;
using GarageOS.Domain.Entities;
using GarageOS.Tests.Integration.TenantIsolation;
using GarageOS.Tests.Integration.TestSupport;
using Microsoft.Extensions.DependencyInjection;

namespace GarageOS.Tests.Integration.Vehicles;

/// <summary>P2-WP2. HTTP-level tests for VehiclesController -- see CustomersApiTests'
/// remarks for the general approach. Focused here on the parts of Vehicle's surface
/// Customer doesn't have: the duplicate-plate warning (DECISIONS.md #12 Decision #5) and
/// the live check-duplicate-plate endpoint.</summary>
[Collection("Integration")]
public class VehiclesApiTests(IntegrationTestFixture fixture)
{
    private async Task<(string Token, Guid GarageId)> SeedAuthenticatedUserAsync(string role = "owner")
    {
        var (_, garage, user) = await AuthTestFixtures.SeedActiveUserAsync(fixture, role: role);
        var tokenService = fixture.Services.GetRequiredService<ITokenService>();
        var token = TestJwtTokenFactory.CreateGarageTenantToken(tokenService, user, garage.Name);
        return (token, garage.Id);
    }

    private static HttpRequestMessage Authorized(HttpMethod method, string url, string token)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
    }

    [Fact]
    public async Task Create_NoExistingDuplicate_ReturnsNoWarning()
    {
        await fixture.ResetDatabaseAsync();
        var (token, garageId) = await SeedAuthenticatedUserAsync();
        var customer = await ResourceSeedHelpers.SeedCustomerAsync(fixture, garageId);
        var client = fixture.CreateClient();

        var request = Authorized(HttpMethod.Post, "/api/v1/vehicles", token);
        request.Content = JsonContent.Create(new CreateVehicleRequest(
            customer.Id, "ABC 123", "lb", "Toyota", "Corolla",
            2020, null, null, null, null, null, null, null, 50000));
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<VehicleMutationResponse>();
        Assert.NotNull(body);
        // Normalization (trim/collapse whitespace/uppercase) applied server-side.
        Assert.Equal("ABC123", body!.Vehicle.PlateNumber);
        Assert.Equal("LB", body.Vehicle.PlateCountry);
        Assert.False(body.DuplicateWarning.HasDuplicates);
        Assert.Empty(body.DuplicateWarning.Matches);
    }

    [Fact]
    public async Task Create_MatchingExistingPlateSameTenant_ReturnsDuplicateWarning_ButStillSucceeds()
    {
        await fixture.ResetDatabaseAsync();
        var (token, garageId) = await SeedAuthenticatedUserAsync();
        var customer1 = await ResourceSeedHelpers.SeedCustomerAsync(fixture, garageId);
        var customer2 = await ResourceSeedHelpers.SeedCustomerAsync(fixture, garageId);
        var client = fixture.CreateClient();

        var firstRequest = Authorized(HttpMethod.Post, "/api/v1/vehicles", token);
        firstRequest.Content = JsonContent.Create(new CreateVehicleRequest(
            customer1.Id, "DUP 999", "LB", "Honda", "Civic",
            null, null, null, null, null, null, null, null, null));
        await client.SendAsync(firstRequest);

        var secondRequest = Authorized(HttpMethod.Post, "/api/v1/vehicles", token);
        // Different raw formatting (lowercase, extra spaces) -- normalization must still
        // recognize this as the same plate per Decision #5.
        secondRequest.Content = JsonContent.Create(new CreateVehicleRequest(
            customer2.Id, "dup   999", "lb", "Toyota", "Yaris",
            null, null, null, null, null, null, null, null, null));
        var secondResponse = await client.SendAsync(secondRequest);

        // DECISIONS.md #12 Decision #5: never a 409, the write always succeeds.
        Assert.Equal(HttpStatusCode.Created, secondResponse.StatusCode);
        var body = await secondResponse.Content.ReadFromJsonAsync<VehicleMutationResponse>();
        Assert.True(body!.DuplicateWarning.HasDuplicates);
        Assert.Single(body.DuplicateWarning.Matches);
        Assert.Equal("DUP999", body.DuplicateWarning.Matches[0].PlateNumber);
    }

    [Fact]
    public async Task Create_MatchingPlateInDifferentTenant_ReturnsNoWarning()
    {
        await fixture.ResetDatabaseAsync();
        var (token, garageId) = await SeedAuthenticatedUserAsync();
        var customer = await ResourceSeedHelpers.SeedCustomerAsync(fixture, garageId);
        var tenants = new TwoTenantFixture();
        await tenants.SeedAsync(fixture);
        var otherCustomer = await ResourceSeedHelpers.SeedCustomerAsync(fixture, tenants.TenantB.Garage.Id);
        // The OTHER tenant owns a vehicle with exactly the normalized plate + country the
        // request below will produce, so a leak in tenant scoping would surface as a warning.
        await using (var otherDb = fixture.CreateAppDbContext(new FakeCurrentTenant { GarageId = tenants.TenantB.Garage.Id }))
        {
            otherDb.Vehicles.Add(new Vehicle
            {
                GarageId = tenants.TenantB.Garage.Id,
                CustomerId = otherCustomer.Id,
                PlateNumber = "XTEN777",
                PlateCountry = "LB",
                Make = "Other",
                Model = "Tenant",
            });
            await otherDb.SaveChangesAsync();
        }
        var client = fixture.CreateClient();

        // Different raw formatting (lowercase, inner whitespace) that normalizes to XTEN777/LB.
        var request = Authorized(HttpMethod.Post, "/api/v1/vehicles", token);
        request.Content = JsonContent.Create(new CreateVehicleRequest(
            customer.Id, "xten 777", " lb ", "Ford", "Focus",
            null, null, null, null, null, null, null, null, null));
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<VehicleMutationResponse>();
        Assert.Equal("XTEN777", body!.Vehicle.PlateNumber);
        Assert.Equal("LB", body.Vehicle.PlateCountry);
        Assert.False(body.DuplicateWarning.HasDuplicates);
        Assert.Empty(body.DuplicateWarning.Matches);
    }

    [Fact]
    public async Task Create_UnknownCustomerId_ReturnsBadRequest()
    {
        await fixture.ResetDatabaseAsync();
        var (token, _) = await SeedAuthenticatedUserAsync();
        var client = fixture.CreateClient();

        var request = Authorized(HttpMethod.Post, "/api/v1/vehicles", token);
        request.Content = JsonContent.Create(new CreateVehicleRequest(
            Guid.NewGuid(), "XYZ111", "LB", "Kia", "Rio",
            null, null, null, null, null, null, null, null, null));
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task CheckDuplicatePlate_LiveEndpoint_ReflectsExistingVehicle()
    {
        await fixture.ResetDatabaseAsync();
        var (token, garageId) = await SeedAuthenticatedUserAsync();
        var customer = await ResourceSeedHelpers.SeedCustomerAsync(fixture, garageId);
        var vehicle = await ResourceSeedHelpers.SeedVehicleAsync(fixture, garageId, customer.Id);
        var client = fixture.CreateClient();

        var request = Authorized(
            HttpMethod.Get,
            $"/api/v1/vehicles/check-duplicate-plate?plateNumber={Uri.EscapeDataString(vehicle.PlateNumber)}&plateCountry=LB",
            token);
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<DuplicatePlateCheckResponse>();
        Assert.True(body!.DuplicateWarning.HasDuplicates);
    }

    [Fact]
    public async Task GetById_CrossTenantId_ReturnsNotFound()
    {
        await fixture.ResetDatabaseAsync();
        var (token, _) = await SeedAuthenticatedUserAsync();
        var tenants = new TwoTenantFixture();
        await tenants.SeedAsync(fixture);
        var otherCustomer = await ResourceSeedHelpers.SeedCustomerAsync(fixture, tenants.TenantB.Garage.Id);
        var otherVehicle = await ResourceSeedHelpers.SeedVehicleAsync(fixture, tenants.TenantB.Garage.Id, otherCustomer.Id);
        var client = fixture.CreateClient();

        var request = Authorized(HttpMethod.Get, $"/api/v1/vehicles/{otherVehicle.Id}", token);
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task SoftDelete_AsMechanic_ReturnsForbidden()
    {
        await fixture.ResetDatabaseAsync();
        var (token, garageId) = await SeedAuthenticatedUserAsync(role: "mechanic");
        var customer = await ResourceSeedHelpers.SeedCustomerAsync(fixture, garageId);
        var vehicle = await ResourceSeedHelpers.SeedVehicleAsync(fixture, garageId, customer.Id);
        var client = fixture.CreateClient();

        var request = Authorized(HttpMethod.Delete, $"/api/v1/vehicles/{vehicle.Id}", token);
        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task SoftDelete_AsOwner_Succeeds_AndVehicleNoLongerListedForCustomer()
    {
        await fixture.ResetDatabaseAsync();
        var (token, garageId) = await SeedAuthenticatedUserAsync(role: "owner");
        var customer = await ResourceSeedHelpers.SeedCustomerAsync(fixture, garageId);
        var vehicle = await ResourceSeedHelpers.SeedVehicleAsync(fixture, garageId, customer.Id);
        var client = fixture.CreateClient();

        var deleteRequest = Authorized(HttpMethod.Delete, $"/api/v1/vehicles/{vehicle.Id}", token);
        var deleteResponse = await client.SendAsync(deleteRequest);
        Assert.Equal(HttpStatusCode.OK, deleteResponse.StatusCode);

        var listRequest = Authorized(HttpMethod.Get, $"/api/v1/customers/{customer.Id}/vehicles", token);
        var listResponse = await client.SendAsync(listRequest);
        var list = await listResponse.Content.ReadFromJsonAsync<List<VehicleSummaryDto>>();

        Assert.DoesNotContain(list!, v => v.Id == vehicle.Id);
    }
}
