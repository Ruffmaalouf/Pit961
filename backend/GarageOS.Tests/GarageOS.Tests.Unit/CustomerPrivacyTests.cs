using GarageOS.Application.Common;

namespace GarageOS.Tests.Unit;

/// <summary>Decision D4: a mechanic receives the customer's first name only.</summary>
public class CustomerPrivacyTests
{
    [Theory]
    [InlineData("Karim", "Haddad", "Karim")]
    [InlineData("Karim Haddad", null, "Karim")]
    [InlineData("Karim\u00A0Haddad", null, "Karim")] // non-breaking space
    [InlineData("Karim\u2003Haddad", "Junior", "Karim")] // em space
    [InlineData("Karim\tHaddad", null, "Karim")]
    [InlineData("  Karim  ", "Haddad", "Karim")]
    [InlineData(null, null, "")]
    public void Mechanic_GetsOnlyTheFirstWhitespaceSeparatedToken(string? first, string? last, string expected)
    {
        Assert.Equal(expected, CustomerPrivacy.DisplayNameFor("mechanic", first, last));
    }

    [Theory]
    [InlineData("owner")]
    [InlineData("manager")]
    [InlineData("advisor")]
    [InlineData("accountant")]
    public void OtherRoles_GetTheFullName(string role)
    {
        Assert.Equal("Karim Haddad", CustomerPrivacy.DisplayNameFor(role, "Karim", "Haddad"));
    }
}
