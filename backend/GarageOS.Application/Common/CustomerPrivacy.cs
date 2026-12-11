namespace GarageOS.Application.Common;

/// <summary>
/// Final decisions contract D4 (matrix Special Rule 6): the single place that decides how a
/// customer's name is shown in a job-facing response. A mechanic sees the customer's FIRST
/// NAME ONLY (first whitespace-separated token); every other role sees the full display name.
/// Phone, WhatsApp, e-mail and last name are never placed in a job-facing DTO at all, so this
/// is the only customer datum a mechanic can receive.
/// </summary>
public static class CustomerPrivacy
{
    /// <summary>True when the role may only see a customer's first name.</summary>
    public static bool FirstNameOnly(string? role) => role is "mechanic";

    /// <summary>Full display name: "First Last" (or "First" when there is no last name).</summary>
    public static string FullName(string? firstName, string? lastName)
    {
        var first = (firstName ?? string.Empty).Trim();
        var last = (lastName ?? string.Empty).Trim();
        return last.Length == 0 ? first : first.Length == 0 ? last : first + " " + last;
    }

    /// <summary>The first whitespace-separated token of the full display name.</summary>
    public static string FirstToken(string? firstName, string? lastName)
    {
        var full = FullName(firstName, lastName);
        // Any Unicode white space ends the first name (a non-breaking space typed or pasted
        // into "First name" must not carry the rest of the name through to a mechanic).
        for (var i = 0; i < full.Length; i++)
        {
            if (char.IsWhiteSpace(full[i]))
            {
                return full[..i];
            }
        }

        return full;
    }

    /// <summary>The customer display name the given role is allowed to see.</summary>
    public static string DisplayNameFor(string? role, string? firstName, string? lastName) =>
        FirstNameOnly(role) ? FirstToken(firstName, lastName) : FullName(firstName, lastName);
}
