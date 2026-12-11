using GarageOS.Application.Abstractions;

namespace GarageOS.Application.Common;

/// <summary>
/// Small, dependency-free input-validation helpers shared by the application services (no
/// validation library by design). Every failure throws <see cref="RequestValidationException"/>
/// carrying a user-presentable sentence, which GlobalExceptionHandler maps to a 400
/// ProblemDetails.
/// </summary>
public static class RequestValidation
{
    /// <summary>Largest magnitude that fits numeric(12,2) -- the precision every money column uses.</summary>
    public const decimal MaxMoney = 9_999_999_999.99m;

    /// <summary>Largest magnitude that fits numeric(12,3) -- the precision quantity columns use.</summary>
    public const decimal MaxQuantity = 999_999_999.999m;

    public const int MinVehicleYear = 1900;

    public static int MaxVehicleYear => DateTime.UtcNow.Year + 2;

    public static void Required(string? value, string label)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new RequestValidationException($"{label} is required.");
        }
    }

    /// <summary>Fix round: free-text length caps (tasks/parts). Null/blank passes; length is
    /// measured on the value as stored.</summary>
    public static void MaxLength(string? value, int max, string label)
    {
        if (value is not null && value.Length > max)
        {
            throw new RequestValidationException($"{label} must be {max} characters or fewer.");
        }
    }

    public static void NotNegative(int? value, string label)
    {
        if (value is < 0)
        {
            throw new RequestValidationException($"{label} must not be negative.");
        }
    }

    public static void Money(decimal value, string label)
    {
        if (value < 0)
        {
            throw new RequestValidationException($"{label} must not be negative.");
        }
        if (value > MaxMoney)
        {
            throw new RequestValidationException($"{label} is too large.");
        }
    }

    public static void PositiveQuantity(decimal value, string label)
    {
        if (value <= 0)
        {
            throw new RequestValidationException($"{label} must be greater than zero.");
        }
        if (value > MaxQuantity)
        {
            throw new RequestValidationException($"{label} is too large.");
        }
    }

    /// <summary>R2: money has at most 2 decimal places (numeric(12,2)); anything finer would be
    /// silently rounded by the database. Trailing zeros are fine (1.50 passes).</summary>
    public const int MoneyDecimals = 2;

    /// <summary>R2: quantities have at most 3 decimal places (numeric(12,3)).</summary>
    public const int QuantityDecimals = 3;

    public const string UnitPriceTooManyDecimals = "Unit price can have at most 2 decimal places.";
    public const string UnitCostTooManyDecimals = "Unit cost can have at most 2 decimal places.";
    public const string QuantityTooManyDecimals = "Quantity can have at most 3 decimal places.";
    public const string OutsourceCostTooManyDecimals = "Outsource cost can have at most 2 decimal places.";
    public const string AmountTooManyDecimals = "Amount can have at most 2 decimal places.";

    /// <summary>Throws <paramref name="message"/> when <paramref name="value"/> carries more
    /// than <paramref name="decimals"/> significant decimal places.</summary>
    public static void MaxDecimals(decimal value, int decimals, string message)
    {
        if (decimal.Round(value, decimals) != value)
        {
            throw new RequestValidationException(message);
        }
    }

    /// <summary>Throws unless the current role is one of <paramref name="allowedRoles"/>.
    /// Depends only on the caller (never on the target resource), so it is safe to run
    /// before any lookup without leaking resource existence.</summary>
    public static void EnsureRole(ICurrentTenant currentTenant, IReadOnlySet<string> allowedRoles, string action)
    {
        if (!allowedRoles.Contains(currentTenant.Role))
        {
            throw new RolePermissionException(action);
        }
    }

    /// <summary>Resolves an optional mechanic reference (primary/secondary/assigned) against
    /// the caller's garage. A user from another tenant, an unknown id, an inactive user and a
    /// non-mechanic all produce the SAME rejection, so the response never reveals whether an
    /// id exists elsewhere.</summary>
    public static async Task EnsureMechanicAsync(
        IUserQueryRepository users, Guid? mechanicId, string label, CancellationToken ct)
    {
        if (mechanicId is { } id && !await users.IsActiveMechanicAsync(id, ct))
        {
            throw new RequestValidationException($"{label} must be an active mechanic in this garage.");
        }
    }
}

/// <summary>Role sets shared by the intake/quoting services. "Front desk" = the roles the
/// approved plan allows to create/edit customers, vehicles, jobs and estimates.</summary>
public static class TextLimits
{
    /// <summary>Fix round: shared free-text caps for repair tasks and job parts.</summary>
    public const int MaxNameLength = 200;
    public const int MaxPartNumberLength = 100;
    public const int MaxSupplierNameLength = 200;
    public const int MaxNotesLength = 2000;

    /// <summary>R3: caps for customer, vehicle, job and estimate free text. The columns are
    /// unbounded `text`; these are application limits with the shared
    /// "&lt;Field&gt; must be N characters or fewer." 400 title.</summary>
    public const int MaxPersonNameLength = 100;
    public const int MaxPhoneLength = 50;
    public const int MaxEmailLength = 254;
    public const int MaxPlateNumberLength = 20;
    public const int MaxPlateCountryLength = 10;
    public const int MaxVehicleFieldLength = 100;
    public const int MaxVinLength = 50;
    public const int MaxJobSourceLength = 50;
    public const int MaxItemDescriptionLength = 500;
    public const int MaxEstimateTypeLength = 50;
    public const int MaxApprovalMethodLength = 50;
    public const int MaxApprovedByNameLength = 200;
}

public static class RoleSets
{
    public static readonly IReadOnlySet<string> FrontDesk =
        new HashSet<string>(StringComparer.Ordinal) { "owner", "manager", "advisor" };

    /// <summary>D3/D4/D9: every garage role except mechanic -- customers (list/search, detail,
    /// vehicles-by-customer), estimates (every endpoint), the duplicate-plate check.</summary>
    public static readonly IReadOnlySet<string> NonMechanic =
        new HashSet<string>(StringComparer.Ordinal) { "owner", "manager", "advisor", "accountant" };

    /// <summary>P2-WP6: roles allowed to VIEW invoices and payments (Accountant is
    /// view-only; Mechanic has no access to money screens).</summary>
    public static readonly IReadOnlySet<string> InvoiceReaders =
        new HashSet<string>(StringComparer.Ordinal) { "owner", "manager", "advisor", "accountant" };

    /// <summary>Applying an estimate discount (permission matrix: Owner unrestricted,
    /// Manager up to the garage cap; every other role has no access).</summary>
    public static readonly IReadOnlySet<string> OwnerManager =
        new HashSet<string>(StringComparer.Ordinal) { "owner", "manager" };

    /// <summary>P2-WP6: voiding an invoice is Owner-only (permission matrix).</summary>
    public static readonly IReadOnlySet<string> OwnerOnly =
        new HashSet<string>(StringComparer.Ordinal) { "owner" };
}
