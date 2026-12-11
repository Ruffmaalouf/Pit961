namespace GarageOS.Application.Common;

/// <summary>
/// Thrown by application services when a request is well-formed JSON but semantically
/// invalid (blank required field, out-of-range number, a reference that does not resolve
/// inside the caller's garage, ...). The message is a short, human-readable sentence that
/// GlobalExceptionHandler surfaces verbatim as the ProblemDetails <c>title</c> of a 400
/// response -- never an internal detail, so it is safe to show to end users. Distinct from
/// RolePermissionException (403) and InvalidJobStatusTransitionException (400 for state
/// machine violations specifically).
/// </summary>
public sealed class RequestValidationException(string title) : Exception(title)
{
    public string Title { get; } = title;
}
