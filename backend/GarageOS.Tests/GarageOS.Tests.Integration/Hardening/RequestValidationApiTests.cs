using System.Net;
using System.Net.Http.Json;
using System.Text;
using GarageOS.Api.Contracts;
using GarageOS.Tests.Integration.TestSupport;
using Microsoft.EntityFrameworkCore;

namespace GarageOS.Tests.Integration.Hardening;

/// <summary>
/// Invalid input on every mutation endpoint must be a 400 ProblemDetails with a meaningful
/// title -- never a 500 from a DB constraint -- and must persist nothing. Payloads are
/// deliberately built as anonymous objects where the typed contracts would not let a bad
/// value through.
/// </summary>
[Collection("Integration")]
public class RequestValidationApiTests(IntegrationTestFixture fixture)
{
    private const string GenericTitle = "One or more validation errors occurred.";

    private static async Task AssertBadRequestWithTitleAsync(HttpResponseMessage response, string label, string? expectedTitle = null)
    {
        Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"{label}: expected 400, got {(int)response.StatusCode}");
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var title = await ProblemAssert.TitleAsync(response);
        Assert.False(string.IsNullOrWhiteSpace(title), $"{label}: missing title");
        Assert.NotEqual(GenericTitle, title);
        if (expectedTitle is not null)
        {
            Assert.Equal(expectedTitle, title);
        }
    }

    // ---- Customer ----------------------------------------------------------------------

    [Theory]
    [InlineData("", "+961 1", "first")]
    [InlineData("   ", "+961 1", "first")]
    [InlineData("Jane", "", "phone")]
    [InlineData("Jane", "   ", "phone")]
    public async Task Customer_BlankRequiredFields_Return400_NothingPersisted(string first, string phone, string label)
    {
        var h = await GarageHarness.CreateAsync(fixture);

        var create = await h.SendAsync("owner", HttpMethod.Post, "/api/v1/customers",
            new CreateCustomerRequest(first, null, phone, null, null, null, false));
        await AssertBadRequestWithTitleAsync(create, $"create/{label}");

        var existing = await h.SeedCustomerAsync();
        var update = await h.SendAsync("owner", HttpMethod.Put, $"/api/v1/customers/{existing.Id}",
            new UpdateCustomerRequest(first, null, phone, null, null, null, false));
        await AssertBadRequestWithTitleAsync(update, $"update/{label}");

        await using var db = h.Db();
        var all = await db.Customers.ToListAsync();
        Assert.Single(all); // only the seeded one
        Assert.Equal("Seed", all[0].FirstName);
    }

    [Fact]
    public async Task Customer_NullPhone_Returns400_NotA500()
    {
        var h = await GarageHarness.CreateAsync(fixture);

        var response = await h.SendAsync("owner", HttpMethod.Post, "/api/v1/customers",
            new { firstName = "Jane", phone = (string?)null, isFleet = false });

        await AssertBadRequestWithTitleAsync(response, "null phone");
    }

    // ---- Vehicle -----------------------------------------------------------------------

    public static TheoryData<string, string, string, string, int?, int?, string> BadVehicles => new()
    {
        { "", "LB", "Toyota", "Corolla", 2015, 10, "plate number" },
        { "ABC1", "", "Toyota", "Corolla", 2015, 10, "plate country" },
        { "ABC1", "LB", "", "Corolla", 2015, 10, "make" },
        { "ABC1", "LB", "Toyota", "  ", 2015, 10, "model" },
        { "ABC1", "LB", "Toyota", "Corolla", 1800, 10, "year too low" },
        { "ABC1", "LB", "Toyota", "Corolla", 3000, 10, "year too high" },
        { "ABC1", "LB", "Toyota", "Corolla", 2015, -1, "negative mileage" },
    };

    [Theory, MemberData(nameof(BadVehicles))]
    public async Task Vehicle_InvalidFields_Return400_NothingPersisted(
        string plate, string country, string make, string model, int? year, int? mileage, string label)
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var customer = await h.SeedCustomerAsync();
        var existing = await h.SeedVehicleAsync(customer.Id);

        var create = await h.SendAsync("owner", HttpMethod.Post, "/api/v1/vehicles",
            new CreateVehicleRequest(customer.Id, plate, country, make, model, year, null, null, null, null, null, null, null, mileage));
        await AssertBadRequestWithTitleAsync(create, $"create/{label}");

        var update = await h.SendAsync("owner", HttpMethod.Put, $"/api/v1/vehicles/{existing.Id}",
            new UpdateVehicleRequest(plate, country, make, model, year, null, null, null, null, null, null, null, mileage));
        await AssertBadRequestWithTitleAsync(update, $"update/{label}");

        await using var db = h.Db();
        var all = await db.Vehicles.ToListAsync();
        Assert.Single(all);
        Assert.Equal("Seed", all[0].Make);
    }

    [Fact]
    public async Task Vehicle_YearTitle_NamesTheRange()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var customer = await h.SeedCustomerAsync();

        var response = await h.SendAsync("owner", HttpMethod.Post, "/api/v1/vehicles",
            new CreateVehicleRequest(customer.Id, "ABC1", "LB", "Toyota", "Corolla", 1800, null, null, null, null, null, null, null, null));

        var title = await ProblemAssert.TitleAsync(response);
        Assert.StartsWith("Year must be between 1900 and ", title);
    }

    // ---- Job ---------------------------------------------------------------------------

    [Fact]
    public async Task Job_NegativeMileage_BlankSource_Return400_NothingPersisted()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var customer = await h.SeedCustomerAsync();
        var vehicle = await h.SeedVehicleAsync(customer.Id);
        var job = await h.SeedJobAsync();

        var negativeMileage = await h.SendAsync("owner", HttpMethod.Post, "/api/v1/jobs",
            new CreateJobRequest(customer.Id, vehicle.Id, null, null, -5, null, null, null, false, "walk_in", false, null, false, null));
        await AssertBadRequestWithTitleAsync(negativeMileage, "create/mileage", "Mileage at intake must not be negative.");

        var blankSource = await h.SendAsync("owner", HttpMethod.Post, "/api/v1/jobs",
            new CreateJobRequest(customer.Id, vehicle.Id, null, null, null, null, null, null, false, " ", false, null, false, null));
        await AssertBadRequestWithTitleAsync(blankSource, "create/source");

        var update = await h.SendAsync("owner", HttpMethod.Put, $"/api/v1/jobs/{job.Id}",
            new UpdateJobIntakeRequest(null, null, -1, "x", null, null, false, false, null));
        await AssertBadRequestWithTitleAsync(update, "update/mileage", "Mileage at intake must not be negative.");

        await using var db = h.Db();
        Assert.Equal(1, await db.Jobs.CountAsync()); // just the seeded one
        Assert.Null((await db.Jobs.SingleAsync()).MileageAtIntake);
    }

    // ---- Estimates ---------------------------------------------------------------------

    public static TheoryData<string, string, decimal, decimal, decimal, string> BadItems => new()
    {
        { "bogus", "Pads", 1, 0, 10, "Item type must be one of: part, labor, service, misc." },
        { "", "Pads", 1, 0, 10, "type" },
        { "part", "  ", 1, 0, 10, "Item description is required." },
        { "part", "Pads", 0, 0, 10, "Item quantity must be greater than zero." },
        { "part", "Pads", -1, 0, 10, "Item quantity must be greater than zero." },
        { "part", "Pads", 1, -1, 10, "Item unit cost must not be negative." },
        { "part", "Pads", 1, 0, -10, "Item unit price must not be negative." },
        { "part", "Pads", 1_000_000_000m, 0, 10, "Item quantity is too large." },
        { "part", "Pads", 1, 0, 99_999_999_999m, "Item unit price is too large." },
        { "part", "Pads", 999_999_999m, 0, 9_999_999_999m, "The estimate total is too large." },
    };

    [Theory, MemberData(nameof(BadItems))]
    public async Task EstimateItems_Invalid_Return400_NothingPersisted_OnCreateAndReplace(
        string type, string description, decimal quantity, decimal unitCost, decimal unitPrice, string expectedTitleOrLabel)
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync();
        var draft = await h.SeedEstimateAsync(job.Id, "draft", subtotal: 0m);
        var bad = new EstimateItemRequest(type, description, null, quantity, unitCost, unitPrice, 0);
        var title = expectedTitleOrLabel.EndsWith('.') ? expectedTitleOrLabel : null;

        var create = await h.SendAsync("owner", HttpMethod.Post, "/api/v1/estimates",
            new CreateEstimateRequest(job.Id, "standard", null, [bad]));
        await AssertBadRequestWithTitleAsync(create, "create", title);

        var replace = await h.SendAsync("owner", HttpMethod.Put, $"/api/v1/estimates/{draft.Id}/items",
            new ReplaceEstimateItemsRequest([bad]));
        await AssertBadRequestWithTitleAsync(replace, "replace", title);

        await using var db = h.Db();
        Assert.Equal(1, await db.Estimates.CountAsync()); // only the seeded draft
        Assert.Equal(0, await db.EstimateItems.CountAsync());
    }

    [Fact]
    public async Task Estimate_BlankType_Returns400_NothingPersisted()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync();

        var response = await h.SendAsync("owner", HttpMethod.Post, "/api/v1/estimates",
            new CreateEstimateRequest(job.Id, "  ", null, []));

        await AssertBadRequestWithTitleAsync(response, "blank estimate type");
        await using var db = h.Db();
        Assert.Equal(0, await db.Estimates.CountAsync());
    }

    [Fact]
    public async Task Estimate_NullItemsAndNullBody_Return400()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync();

        var nullItems = await h.SendAsync("owner", HttpMethod.Post, "/api/v1/estimates",
            new { jobId = job.Id, type = "standard", items = (object?)null });
        await AssertBadRequestWithTitleAsync(nullItems, "null items");

        var emptyApprovalMethod = await h.SendAsync("owner", HttpMethod.Post,
            $"/api/v1/estimates/{(await h.SeedEstimateAsync(job.Id, "sent")).Id}/customer-approval",
            new RecordCustomerApprovalRequest("approved", "  ", null));
        await AssertBadRequestWithTitleAsync(emptyApprovalMethod, "blank approval method", "Approval method is required.");
    }

    [Fact]
    public async Task Estimate_DiscountOver100_Returns400()
    {
        // Negative was already rejected; >100 now is too (it would drive Total negative).
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync();
        var draft = await h.SeedEstimateAsync(job.Id, "draft");

        var response = await h.SendAsync("owner", HttpMethod.Post, $"/api/v1/estimates/{draft.Id}/discount",
            new ApplyDiscountRequest(101m));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    // ---- Repair tasks ------------------------------------------------------------------

    [Fact]
    public async Task RepairTask_BlankName_NegativeOutsourceCost_Return400_NothingPersisted()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync("approved");

        var blankName = await h.SendAsync("owner", HttpMethod.Post, "/api/v1/repair-tasks",
            new CreateRepairTaskRequest(job.Id, "  ", null, null, false, null, null, 0));
        await AssertBadRequestWithTitleAsync(blankName, "blank name");

        var negativeCost = await h.SendAsync("owner", HttpMethod.Post, "/api/v1/repair-tasks",
            new CreateRepairTaskRequest(job.Id, "Brakes", null, null, true, "Acme", -1m, 0));
        await AssertBadRequestWithTitleAsync(negativeCost, "negative outsource cost", "Outsource cost must not be negative.");

        var hugeCost = await h.SendAsync("owner", HttpMethod.Post, "/api/v1/repair-tasks",
            new CreateRepairTaskRequest(job.Id, "Brakes", null, null, true, "Acme", 99_999_999_999m, 0));
        await AssertBadRequestWithTitleAsync(hugeCost, "huge outsource cost", "Outsource cost is too large.");

        await using var db = h.Db();
        Assert.Equal(0, await db.RepairTasks.CountAsync());
    }

    [Fact]
    public async Task JobPart_BlankName_And_Overflow_Return400_NothingPersisted()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync("approved");

        var blank = await h.SendAsync("owner", HttpMethod.Post, "/api/v1/parts",
            new CreateJobPartRequest(job.Id, "  ", null, null, null, 1, 1m, 1m, "garage"));
        Assert.Equal(HttpStatusCode.BadRequest, blank.StatusCode);

        var overflow = await h.SendAsync("owner", HttpMethod.Post, "/api/v1/parts",
            new CreateJobPartRequest(job.Id, "Pads", null, null, null, 1, 1m, 99_999_999_999m, "garage"));
        Assert.Equal(HttpStatusCode.BadRequest, overflow.StatusCode);

        await using var db = h.Db();
        Assert.Equal(0, await db.JobParts.CountAsync());
    }

    // ---- Malformed body ----------------------------------------------------------------

    [Fact]
    public async Task MalformedJson_And_MissingBody_Return400_NotA500()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var token = await h.TokenAsync("owner");

        var malformed = await h.SendWithTokenAsync(token, HttpMethod.Post, "/api/v1/customers",
            new StringContent("{ this is not json", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
        Assert.False(string.IsNullOrWhiteSpace(await ProblemAssert.TitleAsync(malformed)));

        var empty = await h.SendWithTokenAsync(token, HttpMethod.Post, "/api/v1/customers",
            new StringContent("", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);

        var wrongType = await h.SendWithTokenAsync(token, HttpMethod.Post, "/api/v1/estimates",
            new StringContent("{\"jobId\":\"" + Guid.NewGuid() + "\",\"type\":\"standard\",\"items\":[{\"type\":\"part\",\"description\":\"x\",\"quantity\":\"abc\",\"unitCost\":0,\"unitPrice\":1,\"sortOrder\":0}]}",
                Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, wrongType.StatusCode);

        await using var db = h.Db();
        Assert.Equal(0, await db.Customers.CountAsync());
    }
}
