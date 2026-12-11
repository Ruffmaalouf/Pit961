using System.Net;
using System.Text.Json;
using GarageOS.Api.Contracts;
using GarageOS.Domain.Common;
using GarageOS.Domain.Entities;
using GarageOS.Tests.Integration.TestSupport;
using Microsoft.EntityFrameworkCore;

namespace GarageOS.Tests.Integration.Hardening;

/// <summary>
/// Server-side redaction of money fields by role (permission matrix: a Mechanic has no access
/// to prices; an Advisor has no access to parts COST prices). Every assertion goes through
/// HTTP and inspects the raw JSON so a redacted value must be a literal JSON <c>null</c> (not 0,
/// not an absent property), while the stored database values must be untouched.
/// </summary>
[Collection("Integration")]
public class MoneyRedactionApiTests(IntegrationTestFixture fixture)
{
    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    /// <summary>Asserts <paramref name="property"/> exists on the element and is either the expected
    /// number or a JSON null (when <paramref name="expected"/> is null).</summary>
    private static void AssertMoney(JsonElement element, string property, decimal? expected)
    {
        Assert.True(element.TryGetProperty(property, out var value), $"Property '{property}' is missing from the JSON.");
        if (expected is null)
        {
            Assert.Equal(JsonValueKind.Null, value.ValueKind);
        }
        else
        {
            Assert.Equal(JsonValueKind.Number, value.ValueKind);
            Assert.Equal(expected.Value, value.GetDecimal());
        }
    }

    private static async Task<JsonElement> GetOkAsync(GarageHarness h, string role, string url)
    {
        var response = await h.SendAsync(role, HttpMethod.Get, url);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await JsonAsync(response);
    }

    // ---- Job parts: cost hidden from advisor+mechanic, price hidden from mechanic ----------

    // role, expected unitCost, expected unitPrice (seeded part: cost 10, price 20)
    public static TheoryData<string, decimal?, decimal?> PartVisibility => new()
    {
        { "owner", 10m, 20m },
        { "manager", 10m, 20m },
        { "accountant", 10m, 20m },
        { "advisor", null, 20m },
        { "mechanic", null, null },
    };

    [Theory, MemberData(nameof(PartVisibility))]
    public async Task JobPart_GetById_RedactsMoneyByRole(string role, decimal? cost, decimal? price)
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync(JobStatuses.InProgress);
        await h.AssignPrimaryMechanicAsync(job.Id); // D3: mechanic reads are scoped to assigned jobs
        var part = await ResourceSeedHelpers.SeedJobPartAsync(fixture, h.GarageId, job.Id);

        var json = await GetOkAsync(h, role, $"/api/v1/parts/{part.Id}");

        AssertMoney(json, "unitCost", cost);
        AssertMoney(json, "unitPrice", price);
        // Quantity 1: the server line totals equal the unit figures and share their redaction.
        AssertMoney(json, "lineCostTotal", cost);
        AssertMoney(json, "lineTotal", price);
        Assert.Equal("Seed job part", json.GetProperty("name").GetString()); // non-money fields unaffected
    }

    [Theory, MemberData(nameof(PartVisibility))]
    public async Task JobPart_ListByJob_RedactsMoneyByRole(string role, decimal? cost, decimal? price)
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync(JobStatuses.InProgress);
        await h.AssignPrimaryMechanicAsync(job.Id); // D3: mechanic reads are scoped to assigned jobs
        await ResourceSeedHelpers.SeedJobPartAsync(fixture, h.GarageId, job.Id);
        await ResourceSeedHelpers.SeedJobPartAsync(fixture, h.GarageId, job.Id);

        var json = await GetOkAsync(h, role, $"/api/v1/jobs/{job.Id}/parts");

        Assert.Equal(2, json.GetArrayLength());
        foreach (var item in json.EnumerateArray())
        {
            AssertMoney(item, "unitCost", cost);
            AssertMoney(item, "unitPrice", price);
            AssertMoney(item, "lineCostTotal", cost);
            AssertMoney(item, "lineTotal", price);
        }
    }

    // role, expected lineCostTotal, expected lineTotal for parts 1.5 x 0.35 and 0.175 x 3.00
    // (both 0.525 -> 0.53 under the away-from-zero line rule; a client computing in floating
    // point and rounding half-even would show 0.52).
    public static TheoryData<string, decimal?, decimal?> PartLineTotalVisibility => new()
    {
        { "owner", 0.53m, 0.53m },
        { "manager", 0.53m, 0.53m },
        { "accountant", 0.53m, 0.53m },
        { "advisor", null, 0.53m },
        { "mechanic", null, null },
    };

    [Theory, MemberData(nameof(PartLineTotalVisibility))]
    public async Task JobPart_LineTotals_AreServerRoundedAwayFromZero_AndRedactedLikeTheUnitFields(
        string role, decimal? lineCost, decimal? line)
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync(JobStatuses.InProgress);
        await h.AssignPrimaryMechanicAsync(job.Id); // D3: mechanic reads are scoped to assigned jobs
        var a = await h.SendAsync("owner", HttpMethod.Post, "/api/v1/parts",
            new CreateJobPartRequest(job.Id, "Clips", null, null, null, 1.5m, 0.35m, 0.35m, "garage"));
        var b = await h.SendAsync("owner", HttpMethod.Post, "/api/v1/parts",
            new CreateJobPartRequest(job.Id, "Washers", null, null, null, 0.175m, 3m, 3m, "garage"));
        Assert.Equal(HttpStatusCode.Created, a.StatusCode);
        Assert.Equal(HttpStatusCode.Created, b.StatusCode);
        // The owner's own create responses carry the line totals too.
        AssertMoney(await JsonAsync(a), "lineTotal", 0.53m);
        AssertMoney(await JsonAsync(b), "lineCostTotal", 0.53m);

        var list = await GetOkAsync(h, role, $"/api/v1/jobs/{job.Id}/parts");

        Assert.Equal(2, list.GetArrayLength());
        foreach (var item in list.EnumerateArray())
        {
            AssertMoney(item, "lineTotal", line);
            AssertMoney(item, "lineCostTotal", lineCost);
            var single = await GetOkAsync(h, role, $"/api/v1/parts/{item.GetProperty("id").GetGuid()}");
            AssertMoney(single, "lineTotal", line);
            AssertMoney(single, "lineCostTotal", lineCost);
        }
    }

    [Fact]
    public async Task JobPart_Redaction_DoesNotAlterStoredValues()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync(JobStatuses.InProgress);
        await h.AssignPrimaryMechanicAsync(job.Id); // D3: mechanic reads are scoped to assigned jobs
        var part = await ResourceSeedHelpers.SeedJobPartAsync(fixture, h.GarageId, job.Id);

        await GetOkAsync(h, "mechanic", $"/api/v1/parts/{part.Id}");
        await GetOkAsync(h, "advisor", $"/api/v1/jobs/{job.Id}/parts");

        await using var db = h.Db();
        var stored = await db.JobParts.SingleAsync();
        Assert.Equal(10m, stored.UnitCost);
        Assert.Equal(20m, stored.UnitPrice);
    }

    [Fact]
    public async Task JobPart_Create_Owner_ReturnsCostAndPrice()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync(JobStatuses.InProgress);
        await h.AssignPrimaryMechanicAsync(job.Id); // D3: mechanic reads are scoped to assigned jobs

        var response = await h.SendAsync("owner", HttpMethod.Post, "/api/v1/parts",
            new CreateJobPartRequest(job.Id, "Pads", "P-1", null, null, 1, 12m, 30m, "garage"));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var json = await JsonAsync(response);
        AssertMoney(json, "unitCost", 12m);
        AssertMoney(json, "unitPrice", 30m);
        AssertMoney(json, "lineCostTotal", 12m);
        AssertMoney(json, "lineTotal", 30m);
        await using var db = h.Db();
        Assert.Equal(12m, (await db.JobParts.SingleAsync()).UnitCost);
    }

    [Fact]
    public async Task JobPart_Create_Advisor_IgnoresSuppliedCost_StoresZero_RedactsCostInBody()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync(JobStatuses.InProgress);
        await h.AssignPrimaryMechanicAsync(job.Id); // D3: mechanic reads are scoped to assigned jobs

        var response = await h.SendAsync("advisor", HttpMethod.Post, "/api/v1/parts",
            new CreateJobPartRequest(job.Id, "Pads", "P-1", null, null, 1, 999m, 30m, "garage"));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var json = await JsonAsync(response);
        AssertMoney(json, "unitCost", null);
        AssertMoney(json, "unitPrice", 30m);
        AssertMoney(json, "lineCostTotal", null);
        AssertMoney(json, "lineTotal", 30m);
        await using var db = h.Db();
        var stored = await db.JobParts.SingleAsync();
        Assert.Equal(0m, stored.UnitCost);
        Assert.Equal(30m, stored.UnitPrice);
    }

    [Fact]
    public async Task JobPart_Update_Advisor_PreservesStoredCost_ButUpdatesPrice()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync(JobStatuses.InProgress);
        await h.AssignPrimaryMechanicAsync(job.Id); // D3: mechanic reads are scoped to assigned jobs
        var part = await ResourceSeedHelpers.SeedJobPartAsync(fixture, h.GarageId, job.Id); // cost 10, price 20

        var response = await h.SendAsync("advisor", HttpMethod.Put, $"/api/v1/parts/{part.Id}",
            new UpdateJobPartRequest("Renamed", "P-2", 2, 0m, 45m));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await JsonAsync(response);
        AssertMoney(json, "unitCost", null);
        AssertMoney(json, "unitPrice", 45m);
        AssertMoney(json, "lineCostTotal", null);
        AssertMoney(json, "lineTotal", 90m); // 2 x 45.00
        await using var db = h.Db();
        var stored = await db.JobParts.SingleAsync();
        Assert.Equal(10m, stored.UnitCost); // cost the advisor cannot see is preserved, not zeroed
        Assert.Equal(45m, stored.UnitPrice);
        Assert.Equal("Renamed", stored.Name);
    }

    [Fact]
    public async Task JobPart_Update_Owner_CanStillChangeCost()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync(JobStatuses.InProgress);
        await h.AssignPrimaryMechanicAsync(job.Id); // D3: mechanic reads are scoped to assigned jobs
        var part = await ResourceSeedHelpers.SeedJobPartAsync(fixture, h.GarageId, job.Id);

        var response = await h.SendAsync("owner", HttpMethod.Put, $"/api/v1/parts/{part.Id}",
            new UpdateJobPartRequest("Renamed", null, 1, 15m, 25m));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await JsonAsync(response);
        AssertMoney(json, "unitCost", 15m);
        AssertMoney(json, "unitPrice", 25m);
        AssertMoney(json, "lineCostTotal", 15m);
        AssertMoney(json, "lineTotal", 25m);
        await using var db = h.Db();
        Assert.Equal(15m, (await db.JobParts.SingleAsync()).UnitCost);
    }

    [Fact]
    public async Task JobPart_TransitionResponse_Mechanic_RedactsCostAndPrice()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync(JobStatuses.InProgress);
        await h.AssignPrimaryMechanicAsync(job.Id); // D3: mechanic reads are scoped to assigned jobs
        // D10: a mechanic no longer moves parts through procurement; installing an arrived part is theirs.
        var part = await ResourceSeedHelpers.SeedJobPartAsync(fixture, h.GarageId, job.Id, JobPartStatuses.Arrived);

        var response = await h.SendAsync("mechanic", HttpMethod.Post, $"/api/v1/parts/{part.Id}/status-transitions",
            new TransitionJobPartStatusRequest("installed", null, null));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await JsonAsync(response);
        Assert.Equal("installed", json.GetProperty("status").GetString());
        AssertMoney(json, "unitCost", null);
        AssertMoney(json, "unitPrice", null);
        AssertMoney(json, "lineCostTotal", null);
        AssertMoney(json, "lineTotal", null);
        await using var db = h.Db();
        var stored = await db.JobParts.SingleAsync();
        Assert.Equal(10m, stored.UnitCost);
        Assert.Equal(20m, stored.UnitPrice);
    }

    // ---- Repair tasks: outsource cost hidden from advisor+mechanic, billed hidden from mechanic

    public static TheoryData<string, decimal?, decimal?> TaskVisibility => new()
    {
        { "owner", 50m, 80m },
        { "manager", 50m, 80m },
        { "accountant", 50m, 80m },
        { "advisor", null, 80m },
        { "mechanic", null, null },
    };

    private static async Task<RepairTask> SeedOutsourcedTaskAsync(
        IntegrationTestFixture fixture, GarageHarness h, Guid jobId, Guid? assignedMechanicId = null)
    {
        var task = await ResourceSeedHelpers.SeedRepairTaskAsync(fixture, h.GarageId, jobId, assignedMechanicId);
        await using var db = h.Db();
        var tracked = await db.RepairTasks.SingleAsync(t => t.Id == task.Id);
        tracked.Outsourced = true;
        tracked.OutsourceSupplier = "Machine shop";
        tracked.OutsourceCost = 50m;
        tracked.OutsourceBilled = 80m;
        await db.SaveChangesAsync();
        return tracked;
    }

    [Theory, MemberData(nameof(TaskVisibility))]
    public async Task RepairTask_GetById_RedactsMoneyByRole(string role, decimal? cost, decimal? billed)
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync(JobStatuses.InProgress);
        await h.AssignPrimaryMechanicAsync(job.Id); // D3: mechanic reads are scoped to assigned jobs
        var task = await SeedOutsourcedTaskAsync(fixture, h, job.Id);

        var json = await GetOkAsync(h, role, $"/api/v1/repair-tasks/{task.Id}");

        AssertMoney(json, "outsourceCost", cost);
        AssertMoney(json, "outsourceBilled", billed);
        Assert.Equal("Machine shop", json.GetProperty("outsourceSupplier").GetString());
    }

    [Theory, MemberData(nameof(TaskVisibility))]
    public async Task RepairTask_ListByJob_RedactsMoneyByRole(string role, decimal? cost, decimal? billed)
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync(JobStatuses.InProgress);
        await h.AssignPrimaryMechanicAsync(job.Id); // D3: mechanic reads are scoped to assigned jobs
        await SeedOutsourcedTaskAsync(fixture, h, job.Id);

        var json = await GetOkAsync(h, role, $"/api/v1/jobs/{job.Id}/repair-tasks");

        var item = Assert.Single(json.EnumerateArray());
        AssertMoney(item, "outsourceCost", cost);
        AssertMoney(item, "outsourceBilled", billed);
    }

    [Fact]
    public async Task RepairTask_Create_Owner_ReturnsOutsourceCost_AndStoredValueIsIntact()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync(JobStatuses.InProgress);
        await h.AssignPrimaryMechanicAsync(job.Id); // D3: mechanic reads are scoped to assigned jobs

        var response = await h.SendAsync("owner", HttpMethod.Post, "/api/v1/repair-tasks",
            new CreateRepairTaskRequest(job.Id, "Turbo rebuild", null, null, true, "Turbo Ltd", 120m, 0));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var json = await JsonAsync(response);
        AssertMoney(json, "outsourceCost", 120m);
        await using var db = h.Db();
        Assert.Equal(120m, (await db.RepairTasks.SingleAsync()).OutsourceCost);
    }

    [Fact]
    public async Task RepairTask_TransitionResponse_Mechanic_RedactsOutsourceMoney_StoredValuesIntact()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync(JobStatuses.InProgress);
        await h.AssignPrimaryMechanicAsync(job.Id); // D3: mechanic reads are scoped to assigned jobs
        var mechanicId = await h.UserIdAsync("mechanic");
        var task = await SeedOutsourcedTaskAsync(fixture, h, job.Id, mechanicId);

        var response = await h.SendAsync("mechanic", HttpMethod.Post, $"/api/v1/repair-tasks/{task.Id}/status-transitions",
            new TransitionRepairTaskStatusRequest("in_progress"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await JsonAsync(response);
        Assert.Equal("in_progress", json.GetProperty("status").GetString());
        AssertMoney(json, "outsourceCost", null);
        AssertMoney(json, "outsourceBilled", null);
        await using var db = h.Db();
        var stored = await db.RepairTasks.SingleAsync();
        Assert.Equal(50m, stored.OutsourceCost);
        Assert.Equal(80m, stored.OutsourceBilled);
    }

    // ---- Estimates: mechanic sees no money at all; other roles unchanged -------------------

    private static readonly string[] EstimateMoneyFields = ["subtotal", "taxAmount", "discountAmount", "total"];

    private async Task<(GarageHarness H, Job Job, Guid EstimateId)> SeedEstimateViaApiAsync()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync();
        var response = await h.SendAsync("owner", HttpMethod.Post, "/api/v1/estimates",
            new CreateEstimateRequest(job.Id, "standard", null, new[]
            {
                new EstimateItemRequest("part", "Brake pads", null, 2, 5m, 20m, 0),
                new EstimateItemRequest("labor", "Fit pads", null, 1, 0m, 60m, 1),
            }));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var json = await JsonAsync(response);
        // The owner's own create response is not redacted.
        AssertMoney(json, "subtotal", 100m);
        AssertMoney(json, "total", 100m);
        return (h, job, json.GetProperty("id").GetGuid());
    }

    // D5: estimate cost is owner + accountant only (the manager was removed from this set).
    [Theory]
    [InlineData("owner")]
    [InlineData("accountant")]
    public async Task Estimate_GetById_CostRoles_SeeEveryMoneyField(string role)
    {
        var (h, _, estimateId) = await SeedEstimateViaApiAsync();

        var json = await GetOkAsync(h, role, $"/api/v1/estimates/{estimateId}");

        AssertMoney(json, "subtotal", 100m);
        AssertMoney(json, "taxAmount", 0m);
        AssertMoney(json, "discountAmount", 0m);
        AssertMoney(json, "total", 100m);
        var padItem = json.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("type").GetString() == "part");
        AssertMoney(padItem, "unitCost", 5m);
        AssertMoney(padItem, "unitPrice", 20m);
        AssertMoney(padItem, "lineCostTotal", 10m); // 2 x 5.00
        AssertMoney(padItem, "lineTotal", 40m);     // 2 x 20.00
        var labourItem = json.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("type").GetString() == "labor");
        AssertMoney(labourItem, "lineCostTotal", 0m);
        AssertMoney(labourItem, "lineTotal", 60m);
    }

    // role, cost visible, price visible
    public static TheoryData<string, bool, bool> EstimateLineVisibility => new()
    {
        { "owner", true, true },
        { "manager", false, true }, // D5: the manager is estimate-cost-blind
        { "accountant", true, true },
        { "advisor", false, true },
        // D3: a mechanic gets 403 on every estimate endpoint (see the Mechanic_* tests below).

    };

    /// <summary>Residual QA finding: the client used to compute quantity x unitPrice in floating
    /// point and could disagree by a cent with the server's away-from-zero line rule. The
    /// server now returns each line's rounded total; visible lines sum to the visible subtotal,
    /// and each line total is redacted exactly like the unit field it derives from.</summary>
    [Theory, MemberData(nameof(EstimateLineVisibility))]
    public async Task Estimate_LineTotals_AreServerRounded_SumToTheSubtotal_AndRedactedByRole(
        string role, bool seesCost, bool seesPrice)
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var job = await h.SeedJobAsync();
        var created = await h.SendAsync("owner", HttpMethod.Post, "/api/v1/estimates",
            new CreateEstimateRequest(job.Id, "standard", null, new[]
            {
                new EstimateItemRequest("labor", "A", null, 1.5m, 0.35m, 0.35m, 0),  // 0.525 -> 0.53
                new EstimateItemRequest("misc", "B", null, 0.175m, 3m, 3m, 1),       // 0.525 -> 0.53
                new EstimateItemRequest("part", "C", null, 2m, 5m, 20m, 2),          // 40.00 / cost 10.00
            }));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var estimateId = (await JsonAsync(created)).GetProperty("id").GetGuid();

        foreach (var json in new[]
                 {
                     await GetOkAsync(h, role, $"/api/v1/estimates/{estimateId}"),
                     Assert.Single((await GetOkAsync(h, role, $"/api/v1/jobs/{job.Id}/estimates")).EnumerateArray()),
                 })
        {
            var items = json.GetProperty("items").EnumerateArray().ToDictionary(i => i.GetProperty("description").GetString()!);
            AssertMoney(items["A"], "lineTotal", seesPrice ? 0.53m : null);
            AssertMoney(items["B"], "lineTotal", seesPrice ? 0.53m : null);
            AssertMoney(items["C"], "lineTotal", seesPrice ? 40m : null);
            AssertMoney(items["A"], "lineCostTotal", seesCost ? 0.53m : null);
            AssertMoney(items["B"], "lineCostTotal", seesCost ? 0.53m : null);
            AssertMoney(items["C"], "lineCostTotal", seesCost ? 10m : null);
            AssertMoney(json, "subtotal", seesPrice ? 41.06m : null);
            if (seesPrice)
            {
                Assert.Equal(json.GetProperty("subtotal").GetDecimal(),
                    items.Values.Sum(i => i.GetProperty("lineTotal").GetDecimal()));
            }
        }
    }

    /// <summary>Fix round (Security H-1): estimate item cost follows the COST rule, so an
    /// advisor sees every price/total but never <c>unitCost</c> (was: advisors saw cost).</summary>
    [Fact]
    public async Task Estimate_GetById_Advisor_SeesPrices_ButNeverUnitCost()
    {
        var (h, _, estimateId) = await SeedEstimateViaApiAsync();

        var json = await GetOkAsync(h, "advisor", $"/api/v1/estimates/{estimateId}");

        AssertMoney(json, "subtotal", 100m);
        AssertMoney(json, "total", 100m);
        foreach (var item in json.GetProperty("items").EnumerateArray())
        {
            AssertMoney(item, "unitCost", null);
            AssertMoney(item, "lineCostTotal", null);
            Assert.Equal(JsonValueKind.Number, item.GetProperty("unitPrice").ValueKind);
            Assert.Equal(JsonValueKind.Number, item.GetProperty("lineTotal").ValueKind);
        }
    }

    [Fact]
    public async Task Estimate_ListByJob_Advisor_UnitCostIsNull()
    {
        var (h, job, _) = await SeedEstimateViaApiAsync();

        var json = await GetOkAsync(h, "advisor", $"/api/v1/jobs/{job.Id}/estimates");

        var estimate = Assert.Single(json.EnumerateArray());
        AssertMoney(estimate, "total", 100m);
        Assert.All(estimate.GetProperty("items").EnumerateArray().ToList(), i =>
        {
            AssertMoney(i, "unitCost", null);
            AssertMoney(i, "lineCostTotal", null);
            Assert.Equal(JsonValueKind.Number, i.GetProperty("lineTotal").ValueKind);
        });
    }

    /// <summary>D3 (replaces the "mechanic sees every money field as null" read test): a
    /// mechanic now gets 403 on estimate reads, so no estimate body (money or not) reaches them.
    /// Stored values are untouched.</summary>
    [Fact]
    public async Task Estimate_GetById_Mechanic_Is403_NoBody_AndStoredValuesIntact()
    {
        var (h, job, estimateId) = await SeedEstimateViaApiAsync();
        await h.AssignPrimaryMechanicAsync(job.Id); // even on an assigned job

        var response = await h.SendAsync("mechanic", HttpMethod.Get, $"/api/v1/estimates/{estimateId}");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.DoesNotContain("subtotal", await response.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
        await using var db = h.Db();
        var stored = await db.Estimates.SingleAsync();
        Assert.Equal(100m, stored.Subtotal);
        Assert.Equal(100m, stored.Total);
        Assert.Contains(await db.EstimateItems.ToListAsync(), i => i.UnitPrice == 60m);
    }

    [Fact]
    public async Task Estimate_ListByJob_Mechanic_Is403_OwnerSeesValues()
    {
        var (h, job, _) = await SeedEstimateViaApiAsync();
        await h.AssignPrimaryMechanicAsync(job.Id);

        var asMechanic = await h.SendAsync("mechanic", HttpMethod.Get, $"/api/v1/jobs/{job.Id}/estimates");
        var asOwner = await GetOkAsync(h, "owner", $"/api/v1/jobs/{job.Id}/estimates");

        Assert.Equal(HttpStatusCode.Forbidden, asMechanic.StatusCode);
        Assert.DoesNotContain("total", await asMechanic.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
        var ownerEstimate = Assert.Single(asOwner.EnumerateArray());
        AssertMoney(ownerEstimate, "total", 100m);
    }

    /// <summary>D5: a manager reads every estimate price/total but never cost.</summary>
    [Fact]
    public async Task Estimate_GetAndList_Manager_SeesPrices_ButNeverUnitCost()
    {
        var (h, job, estimateId) = await SeedEstimateViaApiAsync();

        foreach (var json in new[]
                 {
                     await GetOkAsync(h, "manager", $"/api/v1/estimates/{estimateId}"),
                     Assert.Single((await GetOkAsync(h, "manager", $"/api/v1/jobs/{job.Id}/estimates")).EnumerateArray()),
                 })
        {
            AssertMoney(json, "subtotal", 100m);
            AssertMoney(json, "total", 100m);
            foreach (var item in json.GetProperty("items").EnumerateArray())
            {
                AssertMoney(item, "unitCost", null);
                AssertMoney(item, "lineCostTotal", null);
                Assert.Equal(JsonValueKind.Number, item.GetProperty("unitPrice").ValueKind);
                Assert.Equal(JsonValueKind.Number, item.GetProperty("lineTotal").ValueKind);
            }
        }
    }

    /// <summary>Fix round (Security H-1; replaces "Estimate_MutationResponses_Advisor_RemainUnredacted",
    /// which asserted the advisor saw cost). Every estimate mutation response an advisor can
    /// trigger redacts <c>unitCost</c> while keeping prices.</summary>
    [Fact]
    public async Task Estimate_MutationResponses_Advisor_UnitCostIsNull_PricesVisible()
    {
        var (h, _, estimateId) = await SeedEstimateViaApiAsync();
        var current = await GetOkAsync(h, "advisor", $"/api/v1/estimates/{estimateId}");
        var keep = current.GetProperty("items").EnumerateArray().First();

        var replace = await h.SendAsync("advisor", HttpMethod.Put, $"/api/v1/estimates/{estimateId}/items",
            new ReplaceEstimateItemsRequest(new[]
            {
                new EstimateItemRequest("part", "Rotor", null, 1, null, 90m, 0, keep.GetProperty("id").GetGuid()),
            }));
        Assert.Equal(HttpStatusCode.OK, replace.StatusCode);
        var replaced = await JsonAsync(replace);
        AssertMoney(replaced, "subtotal", 90m);
        AssertAdvisorLine(replaced.GetProperty("items").EnumerateArray().Single());

        var submit = await h.SendAsync("advisor", HttpMethod.Post, $"/api/v1/estimates/{estimateId}/submit");
        Assert.Equal(HttpStatusCode.OK, submit.StatusCode);
        AssertAdvisorLine((await JsonAsync(submit)).GetProperty("items").EnumerateArray().Single());

        var approve = await h.SendAsync("advisor", HttpMethod.Post, $"/api/v1/estimates/{estimateId}/customer-approval",
            new RecordCustomerApprovalRequest("approved", "in_person", "Jane"));
        Assert.Equal(HttpStatusCode.OK, approve.StatusCode);
        var approved = await JsonAsync(approve);
        AssertAdvisorLine(approved.GetProperty("items").EnumerateArray().Single());
        AssertMoney(approved, "approvedTotal", 90m);

        var revise = await h.SendAsync("advisor", HttpMethod.Post, $"/api/v1/estimates/{estimateId}/revisions");
        Assert.Equal(HttpStatusCode.Created, revise.StatusCode);
        AssertAdvisorLine((await JsonAsync(revise)).GetProperty("items").EnumerateArray().Single());

        // The single 1 x 90.00 line: cost and its line cost total hidden, price and line total shown.
        static void AssertAdvisorLine(JsonElement line)
        {
            AssertMoney(line, "unitCost", null);
            AssertMoney(line, "lineCostTotal", null);
            AssertMoney(line, "unitPrice", 90m);
            AssertMoney(line, "lineTotal", 90m);
        }
    }

    [Fact]
    public async Task Estimate_AdvisorReplace_PreservesStoredCostOnMatchedLines_NewLineStoresZero_SuppliedCostIgnored()
    {
        var (h, _, estimateId) = await SeedEstimateViaApiAsync();
        Guid padsId, labourId;
        await using (var db = h.Db())
        {
            padsId = (await db.EstimateItems.SingleAsync(i => i.Description == "Brake pads")).Id;
            labourId = (await db.EstimateItems.SingleAsync(i => i.Description == "Fit pads")).Id;
        }

        var response = await h.SendAsync("advisor", HttpMethod.Put, $"/api/v1/estimates/{estimateId}/items",
            new ReplaceEstimateItemsRequest(new[]
            {
                // matched line, advisor tries to overwrite the 5.00 cost -> ignored, stays 5.00
                new EstimateItemRequest("part", "Brake pads (premium)", null, 2, 999m, 25m, 0, padsId),
                // new line, advisor supplies a cost -> ignored, stored as 0
                new EstimateItemRequest("part", "Rotor", null, 1, 40m, 90m, 1),
                // labour line omitted -> removed
            }));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await using var check = h.Db();
        var items = await check.EstimateItems.ToListAsync();
        Assert.Equal(2, items.Count);
        var pads = Assert.Single(items, i => i.Id == padsId);
        Assert.Equal(5m, pads.UnitCost);
        Assert.Equal(25m, pads.UnitPrice);
        Assert.Equal("Brake pads (premium)", pads.Description);
        var rotor = Assert.Single(items, i => i.Description == "Rotor");
        Assert.Equal(0m, rotor.UnitCost);
        Assert.Equal(90m, rotor.UnitPrice);
        Assert.DoesNotContain(items, i => i.Id == labourId);
        Assert.Equal(140m, (await check.Estimates.SingleAsync()).Subtotal); // 2x25 + 90
    }

    [Theory]
    [InlineData("labor", null)]   // type changed
    [InlineData("part", "BP-99")] // part number changed
    [InlineData("misc", "X-1")]   // both changed
    public async Task Estimate_AdvisorReplace_MatchedLineWithChangedTypeOrPartNumber_ResetsStoredCostToZero(
        string type, string? partNumber)
    {
        // Security re-verification (LOW): the stored cost belongs to the ORIGINAL item; a
        // cost-blind caller who turns the line into a different item must not carry it over.
        var (h, _, estimateId) = await SeedEstimateViaApiAsync();
        Guid padsId;
        await using (var db = h.Db())
        {
            padsId = (await db.EstimateItems.SingleAsync(i => i.Description == "Brake pads")).Id;
        }

        var response = await h.SendAsync("advisor", HttpMethod.Put, $"/api/v1/estimates/{estimateId}/items",
            new ReplaceEstimateItemsRequest(new[] { new EstimateItemRequest(type, "Changed item", partNumber, 1, 999m, 30m, 0, padsId) }));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await using var check = h.Db();
        var line = await check.EstimateItems.SingleAsync();
        Assert.Equal(padsId, line.Id); // still updated in place
        Assert.Equal(0m, line.UnitCost);
        Assert.Equal((type, partNumber, 30m), (line.Type, line.PartNumber, line.UnitPrice));
    }

    [Fact]
    public async Task Estimate_AdvisorReplace_MatchedLineWithSameTypeAndPartNumber_KeepsStoredCost_EmptyPartNumberEqualsMissing()
    {
        var (h, _, estimateId) = await SeedEstimateViaApiAsync();
        Guid padsId;
        await using (var db = h.Db())
        {
            padsId = (await db.EstimateItems.SingleAsync(i => i.Description == "Brake pads")).Id;
        }

        // Stored part number is null; an empty string from the client is the same item.
        var response = await h.SendAsync("advisor", HttpMethod.Put, $"/api/v1/estimates/{estimateId}/items",
            new ReplaceEstimateItemsRequest(new[] { new EstimateItemRequest("part", "Renamed pads", "", 3, 999m, 30m, 0, padsId) }));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await using var check = h.Db();
        Assert.Equal(5m, (await check.EstimateItems.SingleAsync()).UnitCost);
    }

    /// <summary>D5 (was "...UsesTheManagersSuppliedCost"): the manager now takes the advisor's
    /// cost-blind write path -- turning a line into a different item resets its stored cost to
    /// zero and the manager's supplied cost is ignored.</summary>
    [Fact]
    public async Task Estimate_ManagerReplace_MatchedLineWithChangedType_ResetsStoredCostToZero_SuppliedCostIgnored()
    {
        var (h, _, estimateId) = await SeedEstimateViaApiAsync();
        Guid padsId;
        await using (var db = h.Db())
        {
            padsId = (await db.EstimateItems.SingleAsync(i => i.Description == "Brake pads")).Id;
        }

        var response = await h.SendAsync("manager", HttpMethod.Put, $"/api/v1/estimates/{estimateId}/items",
            new ReplaceEstimateItemsRequest(new[] { new EstimateItemRequest("labor", "Now labour", null, 1, 12m, 30m, 0, padsId) }));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await using var check = h.Db();
        Assert.Equal(0m, (await check.EstimateItems.SingleAsync()).UnitCost);
    }

    /// <summary>D5 (was "Estimate_ManagerReplace_StillSetsCost"): a manager-supplied cost on a
    /// new line is ignored (stored 0) and the response redacts unitCost; a matched line keeps
    /// the stored cost the manager cannot see.</summary>
    [Fact]
    public async Task Estimate_ManagerReplace_CannotSetCost_KeepsStoredCostOnMatchedLine_RedactsCostInBody()
    {
        var (h, _, estimateId) = await SeedEstimateViaApiAsync();
        Guid padsId;
        await using (var db = h.Db())
        {
            padsId = (await db.EstimateItems.SingleAsync(i => i.Description == "Brake pads")).Id;
        }

        var response = await h.SendAsync("manager", HttpMethod.Put, $"/api/v1/estimates/{estimateId}/items",
            new ReplaceEstimateItemsRequest(new[]
            {
                new EstimateItemRequest("part", "Brake pads", null, 2, 999m, 20m, 0, padsId),
                new EstimateItemRequest("part", "Rotor", null, 1, 40m, 90m, 1),
            }));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        foreach (var line in (await JsonAsync(response)).GetProperty("items").EnumerateArray())
        {
            AssertMoney(line, "unitCost", null);
            AssertMoney(line, "lineCostTotal", null);
        }
        await using var check = h.Db();
        Assert.Equal(5m, (await check.EstimateItems.SingleAsync(i => i.Id == padsId)).UnitCost);
        Assert.Equal(0m, (await check.EstimateItems.SingleAsync(i => i.Description == "Rotor")).UnitCost);
    }

    [Theory]
    [InlineData("advisor")]
    [InlineData("owner")]
    public async Task Estimate_Replace_WithAnotherEstimatesItemId_Is400_NothingChanges(string role)
    {
        var (h, job, estimateId) = await SeedEstimateViaApiAsync();
        var other = await h.SendAsync("owner", HttpMethod.Post, "/api/v1/estimates",
            new CreateEstimateRequest(job.Id, "standard", null, new[] { new EstimateItemRequest("part", "Other", null, 1, 1m, 10m, 0) }));
        var foreignId = (await JsonAsync(other)).GetProperty("items").EnumerateArray().Single().GetProperty("id").GetGuid();

        var response = await h.SendAsync(role, HttpMethod.Put, $"/api/v1/estimates/{estimateId}/items",
            new ReplaceEstimateItemsRequest(new[] { new EstimateItemRequest("part", "Hijack", null, 1, 1m, 1m, 0, foreignId) }));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("An estimate item id is not part of this estimate.", await ProblemAssert.TitleAsync(response));
        await using var db = h.Db();
        Assert.Equal("Other", (await db.EstimateItems.SingleAsync(i => i.Id == foreignId)).Description);
        Assert.Equal(2, await db.EstimateItems.CountAsync(i => i.EstimateId == estimateId));
    }

    [Fact]
    public async Task Estimate_Mechanic_CannotMutate_SoNoMutationBodyCanLeakMoney()
    {
        var (h, _, estimateId) = await SeedEstimateViaApiAsync();

        var replace = await h.SendAsync("mechanic", HttpMethod.Put, $"/api/v1/estimates/{estimateId}/items",
            new ReplaceEstimateItemsRequest(new[] { new EstimateItemRequest("part", "Rotor", null, 1, 40m, 90m, 0) }));
        var revision = await h.SendAsync("mechanic", HttpMethod.Post, $"/api/v1/estimates/{estimateId}/revisions");

        Assert.Equal(HttpStatusCode.Forbidden, replace.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, revision.StatusCode);
        Assert.DoesNotContain("subtotal", await replace.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
    }

    // ---- Customer detail: balance summary + per-job invoice totals ------------------------

    private async Task<(GarageHarness H, Customer Customer)> SeedCustomerWithInvoicedJobAsync()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var customer = await h.SeedCustomerAsync();
        var vehicle = await h.SeedVehicleAsync(customer.Id);
        var owner = await h.UserIdAsync("owner");
        await using (var db = h.Db())
        {
            var job = new Job
            {
                GarageId = h.GarageId,
                JobNumber = "J-REDACT-1",
                CustomerId = customer.Id,
                VehicleId = vehicle.Id,
                CreatedBy = owner,
                Status = JobStatuses.Invoiced,
            };
            db.Jobs.Add(job);
            await db.SaveChangesAsync();
            db.Invoices.Add(new Invoice
            {
                GarageId = h.GarageId,
                JobId = job.Id,
                InvoiceNumber = "INV-REDACT-1",
                Status = "unpaid",
                Subtotal = 100m,
                Total = 100m,
            });
            await db.SaveChangesAsync();
        }
        return (h, customer);
    }

    [Theory]
    [InlineData("owner")]
    [InlineData("manager")]
    [InlineData("advisor")]
    [InlineData("accountant")]
    public async Task CustomerDetail_NonMechanicRoles_SeeBalanceAndInvoiceTotals(string role)
    {
        var (h, customer) = await SeedCustomerWithInvoicedJobAsync();

        var json = await GetOkAsync(h, role, $"/api/v1/customers/{customer.Id}");

        var balance = json.GetProperty("balanceSummary");
        Assert.Equal(JsonValueKind.Object, balance.ValueKind);
        AssertMoney(balance, "totalInvoiced", 100m);
        AssertMoney(balance, "outstandingBalance", 100m);
        var recent = Assert.Single(json.GetProperty("jobsHistory").GetProperty("recentJobs").EnumerateArray());
        AssertMoney(recent, "invoiceTotal", 100m);
    }

    /// <summary>D4 (replaces "...BalanceSummaryIsNull_AndInvoiceTotalsAreNull"): a mechanic has
    /// no access to customer records at all -- 403, no body.</summary>
    [Fact]
    public async Task CustomerDetail_Mechanic_Is403_NoBody()
    {
        var (h, customer) = await SeedCustomerWithInvoicedJobAsync();

        var response = await h.SendAsync("mechanic", HttpMethod.Get, $"/api/v1/customers/{customer.Id}");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("balanceSummary", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("J-REDACT-1", body);
        await using var db = h.Db();
        Assert.Equal(100m, (await db.Invoices.SingleAsync()).Total);
    }
}
