using GarageOS.Application.Abstractions;
using GarageOS.Application.Common;

namespace GarageOS.Tests.Unit;

/// <summary>Unit coverage for the shared validation helpers and the mechanic-assignment
/// check as RepairTaskService applies it (the HTTP-level suites cover the other services).</summary>
public class RequestValidationTests
{
    private sealed class FakeTenant : ICurrentTenant
    {
        public Guid GarageId { get; init; } = Guid.NewGuid();
        public Guid UserId { get; init; } = Guid.NewGuid();
        public string Role { get; init; } = "owner";
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Required_BlankValues_ThrowWithLabelledTitle(string? value)
    {
        var ex = Assert.Throws<RequestValidationException>(() => RequestValidation.Required(value, "First name"));
        Assert.Equal("First name is required.", ex.Title);
    }

    [Fact]
    public void Required_NonBlank_Passes() => RequestValidation.Required("x", "Anything");

    [Fact]
    public void Money_And_Quantity_Bounds()
    {
        RequestValidation.Money(0m, "m");
        RequestValidation.Money(RequestValidation.MaxMoney, "m");
        Assert.Throws<RequestValidationException>(() => RequestValidation.Money(-0.01m, "m"));
        Assert.Throws<RequestValidationException>(() => RequestValidation.Money(RequestValidation.MaxMoney + 0.01m, "m"));

        RequestValidation.PositiveQuantity(0.001m, "q");
        Assert.Throws<RequestValidationException>(() => RequestValidation.PositiveQuantity(0m, "q"));
        Assert.Throws<RequestValidationException>(() => RequestValidation.PositiveQuantity(RequestValidation.MaxQuantity + 1, "q"));
    }

    [Fact]
    public void EnsureRole_DeniedRole_ThrowsRolePermissionException()
    {
        var tenant = new FakeTenant { Role = "mechanic" };
        Assert.Throws<RolePermissionException>(() => RequestValidation.EnsureRole(tenant, RoleSets.FrontDesk, "X"));
        RequestValidation.EnsureRole(new FakeTenant { Role = "advisor" }, RoleSets.FrontDesk, "X");
    }

    [Fact]
    public async Task EnsureMechanic_NullIsAllowed_UnknownIsRejected_KnownAccepted()
    {
        var users = new FakeUserQueryRepository();
        var known = Guid.NewGuid();
        users.ActiveMechanicIds.Add(known);

        await RequestValidation.EnsureMechanicAsync(users, null, "Primary mechanic", default);
        await RequestValidation.EnsureMechanicAsync(users, known, "Primary mechanic", default);
        var ex = await Assert.ThrowsAsync<RequestValidationException>(
            () => RequestValidation.EnsureMechanicAsync(users, Guid.NewGuid(), "Primary mechanic", default));
        Assert.Equal("Primary mechanic must be an active mechanic in this garage.", ex.Title);
    }
}
