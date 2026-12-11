using GarageOS.Application.Common;

namespace GarageOS.Tests.Unit;

public class MoneyVisibilityTests
{
    [Theory]
    [InlineData("owner", true)]
    [InlineData("manager", true)]
    [InlineData("accountant", true)]
    [InlineData("advisor", false)]
    [InlineData("mechanic", false)]
    public void CanSeeCost_MatchesPermissionMatrix(string role, bool expected) =>
        Assert.Equal(expected, MoneyVisibility.CanSeeCost(role));

    [Theory]
    [InlineData("owner", true)]
    [InlineData("manager", true)]
    [InlineData("advisor", true)]
    [InlineData("accountant", true)]
    [InlineData("mechanic", false)]
    public void CanSeePrices_MatchesPermissionMatrix(string role, bool expected) =>
        Assert.Equal(expected, MoneyVisibility.CanSeePrices(role));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("superuser")]
    [InlineData("Owner")] // role claims are lower-case; anything else is unknown, hence least privileged
    public void UnknownOrBlankRole_IsLeastPrivileged(string? role)
    {
        Assert.False(MoneyVisibility.CanSeeCost(role));
        Assert.False(MoneyVisibility.CanSeePrices(role));
        Assert.Null(MoneyVisibility.CostOrNull(role, 12m));
        Assert.Null(MoneyVisibility.PriceOrNull(role, 12m));
        Assert.False(MoneyVisibility.CanSeeEstimateCost(role));
        Assert.Null(MoneyVisibility.EstimateCostOrNull(role, 12m));
    }

    [Fact]
    public void OrNull_ReturnsValueWhenVisible_AndNullNeverZeroWhenHidden()
    {
        Assert.Equal(12m, MoneyVisibility.CostOrNull("owner", 12m));
        Assert.Equal(12m, MoneyVisibility.PriceOrNull("advisor", 12m));
        Assert.Null(MoneyVisibility.CostOrNull("advisor", 12m));
        Assert.Null(MoneyVisibility.PriceOrNull("mechanic", 12m));
        Assert.Null(MoneyVisibility.PriceOrNull("owner", null));
    }

    // D5: the estimate-cost rule is narrower than the part/task-cost rule.
    [Theory]
    [InlineData("owner", true, true)]
    [InlineData("accountant", true, true)]
    [InlineData("manager", false, true)]
    [InlineData("advisor", false, false)]
    [InlineData("mechanic", false, false)]
    public void EstimateCost_IsOwnerAndAccountantOnly_PartCostAlsoIncludesManager(string role, bool estimateCost, bool partCost)
    {
        Assert.Equal(estimateCost, MoneyVisibility.CanSeeEstimateCost(role));
        Assert.Equal(partCost, MoneyVisibility.CanSeeCost(role));
        Assert.Equal(estimateCost ? 7m : null, MoneyVisibility.EstimateCostOrNull(role, 7m));
    }
}
