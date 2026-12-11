using System.Net;
using System.Text;
using System.Text.Json;
using GarageOS.Tests.Integration.TestSupport;

namespace GarageOS.Tests.Integration.Hardening;

/// <summary>Fix round (small items): a body that cannot be parsed gets the fixed ProblemDetails
/// title "The request body is invalid.", and neither the title nor the <c>errors</c>
/// dictionary ever carries CLR type names; ordinary field validation keeps its message.</summary>
[Collection("Integration")]
public class RequestBodyProblemDetailsTests(IntegrationTestFixture fixture)
{
    private static async Task<(HttpStatusCode Status, string Body, string? Title)> PostRawAsync(
        GarageHarness h, string url, string json)
    {
        var response = await h.SendWithTokenAsync(await h.TokenAsync("owner"), HttpMethod.Post, url,
            new StringContent(json, Encoding.UTF8, "application/json"));
        var body = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(body);
        var title = doc.RootElement.TryGetProperty("title", out var t) ? t.GetString() : null;
        return (response.StatusCode, body, title);
    }

    private static void AssertNoClrNames(string body)
    {
        Assert.DoesNotContain("System.", body);
        Assert.DoesNotContain("Nullable`1", body);
        Assert.DoesNotContain("GarageOS.", body);
        Assert.DoesNotContain("could not be converted", body);
    }

    [Theory]
    [InlineData("{ \"jobId\": ")]                                               // malformed JSON
    [InlineData("{ \"jobId\": \"not-a-guid\", \"type\": \"standard\", \"items\": [] }")] // wrong type (Guid)
    [InlineData("{ \"jobId\": \"00000000-0000-0000-0000-000000000001\", \"type\": \"standard\", \"items\": [ { \"type\": \"part\", \"description\": \"x\", \"quantity\": \"lots\", \"unitPrice\": 1, \"sortOrder\": 0 } ] }")] // wrong type (decimal)
    public async Task UnparseableBody_Is400_WithTheFixedTitle_AndNoClrTypeNames(string json)
    {
        var h = await GarageHarness.CreateAsync(fixture);

        var (status, body, title) = await PostRawAsync(h, "/api/v1/estimates", json);

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal("The request body is invalid.", title);
        AssertNoClrNames(body);
    }

    [Fact]
    public async Task MissingRequiredField_KeepsTheFieldMessageAsTitle()
    {
        var h = await GarageHarness.CreateAsync(fixture);
        var customer = await h.SeedCustomerAsync();
        var json = "{ \"customerId\": \"" + customer.Id + "\", \"plateNumber\": \"123\", \"plateCountry\": \"LB\", \"model\": \"Civic\" }";

        var (status, body, title) = await PostRawAsync(h, "/api/v1/vehicles", json);

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal("The Make field is required.", title);
        AssertNoClrNames(body);
    }
}
