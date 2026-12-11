using System.Text.RegularExpressions;
using GarageOS.Application.Abstractions;
using GarageOS.Application.Common;
using GarageOS.Application.Jobs;
using GarageOS.Domain.Entities;

namespace GarageOS.Application.Vehicles;

public sealed record CreateVehicleFields(
    Guid CustomerId, string PlateNumber, string PlateCountry, string Make, string Model,
    int? Year, string? Color, string? Vin, string? Engine, string? EngineCode,
    string? Transmission, string? Drivetrain, string? FuelType, int? CurrentMileage);

public sealed record UpdateVehicleFields(
    string PlateNumber, string PlateCountry, string Make, string Model,
    int? Year, string? Color, string? Vin, string? Engine, string? EngineCode,
    string? Transmission, string? Drivetrain, string? FuelType, int? CurrentMileage);

public enum VehicleMutationFailure { CustomerNotFound }

/// <summary>Vehicle is null iff Failure is set. DuplicateWarnings is always populated
/// (possibly empty) when Vehicle is non-null -- DECISIONS.md #12 Decision #5: this is
/// informational only, the write always succeeds regardless of duplicates found.</summary>
public sealed record VehicleMutationResult(
    Vehicle? Vehicle, IReadOnlyList<DuplicateVehicleMatch> DuplicateWarnings, VehicleMutationFailure? Failure)
{
    public static VehicleMutationResult Ok(Vehicle vehicle, IReadOnlyList<DuplicateVehicleMatch> warnings) =>
        new(vehicle, warnings, null);

    public static VehicleMutationResult CustomerNotFound() => new(null, [], VehicleMutationFailure.CustomerNotFound);
}

public sealed record VehicleSoftDeleteResult(bool HadOpenJobs);

/// <summary>
/// P2-WP2. Application-service mutation path for Vehicle. Never writes to Customer --
/// only reads it (via ICustomerQueryRepository) to confirm the parent exists before a
/// create/update that changes CustomerId would apply (Phase 2 scope: CustomerId is
/// create-time only, never changed by Update -- re-assigning a vehicle to a different
/// customer is out of scope, not specced by any ratified decision or the P2-WP9 design
/// audit).
/// </summary>
public sealed class VehicleManagementService(
    IVehicleMutationRepository vehicles,
    IVehicleQueryRepository vehiclesRead,
    ICustomerQueryRepository customersRead,
    ICurrentTenant currentTenant,
    JobAccessScope accessScope)
{
    private static readonly Regex WhitespaceRegex = new(@"\s+", RegexOptions.Compiled);

    /// <summary>Normalization mechanism per technical-architect's P2-WP2 design §3: trim,
    /// collapse/remove internal whitespace, uppercase. The stored column value IS the
    /// canonical normalized form -- there is no separate raw/normalized pair of columns.
    /// Hyphen handling is deliberately left alone (not stripped) -- real-world plate
    /// formats vary and this is a documented, tunable business-analyst call, not an
    /// architectural one; the normalization mechanism itself is what's fixed.</summary>
    private static string NormalizePlateNumber(string raw) => WhitespaceRegex.Replace(raw.Trim(), "").ToUpperInvariant();

    private static string NormalizePlateCountry(string raw) => raw.Trim().ToUpperInvariant();

    private static void ValidateVehicle(
        string plateNumber, string plateCountry, string make, string model, int? year, int? mileage)
    {
        RequestValidation.Required(plateNumber, "Plate number");
        RequestValidation.Required(plateCountry, "Plate country");
        RequestValidation.Required(make, "Make");
        RequestValidation.Required(model, "Model");
        // R3: caps measured on the trimmed value (plates are stored normalized).
        RequestValidation.MaxLength(plateNumber.Trim(), TextLimits.MaxPlateNumberLength, "Plate number");
        RequestValidation.MaxLength(plateCountry.Trim(), TextLimits.MaxPlateCountryLength, "Plate country");
        RequestValidation.MaxLength(make, TextLimits.MaxVehicleFieldLength, "Make");
        RequestValidation.MaxLength(model, TextLimits.MaxVehicleFieldLength, "Model");
        if (year is { } y && (y < RequestValidation.MinVehicleYear || y > RequestValidation.MaxVehicleYear))
        {
            throw new RequestValidationException(
                $"Year must be between {RequestValidation.MinVehicleYear} and {RequestValidation.MaxVehicleYear}.");
        }
        RequestValidation.NotNegative(mileage, "Mileage");
    }

    /// <summary>R3: caps for the optional descriptive vehicle fields.</summary>
    private static void ValidateVehicleDetails(
        string? color, string? vin, string? engine, string? engineCode, string? transmission, string? drivetrain, string? fuelType)
    {
        RequestValidation.MaxLength(color, TextLimits.MaxVehicleFieldLength, "Color");
        RequestValidation.MaxLength(vin, TextLimits.MaxVinLength, "VIN");
        RequestValidation.MaxLength(engine, TextLimits.MaxVehicleFieldLength, "Engine");
        RequestValidation.MaxLength(engineCode, TextLimits.MaxVehicleFieldLength, "Engine code");
        RequestValidation.MaxLength(transmission, TextLimits.MaxVehicleFieldLength, "Transmission");
        RequestValidation.MaxLength(drivetrain, TextLimits.MaxVehicleFieldLength, "Drivetrain");
        RequestValidation.MaxLength(fuelType, TextLimits.MaxVehicleFieldLength, "Fuel type");
    }

    public async Task<VehicleMutationResult> CreateAsync(CreateVehicleFields fields, CancellationToken ct = default)
    {
        RequestValidation.EnsureRole(currentTenant, RoleSets.FrontDesk, "Vehicle.Create");
        ValidateVehicle(fields.PlateNumber, fields.PlateCountry, fields.Make, fields.Model, fields.Year, fields.CurrentMileage);
        ValidateVehicleDetails(fields.Color, fields.Vin, fields.Engine, fields.EngineCode, fields.Transmission, fields.Drivetrain, fields.FuelType);

        var customer = await customersRead.FindByIdAsync(fields.CustomerId, ct);
        if (customer is null)
        {
            return VehicleMutationResult.CustomerNotFound();
        }

        var normalizedPlate = NormalizePlateNumber(fields.PlateNumber);
        var normalizedCountry = NormalizePlateCountry(fields.PlateCountry);

        // Pre-check query -- DECISIONS.md #12 Decision #5. Never throws, never blocks;
        // the write below always proceeds regardless of this result.
        var duplicates = await vehiclesRead.FindDuplicatePlateCandidatesAsync(
            normalizedPlate, normalizedCountry, excludeVehicleId: null, ct);

        var vehicle = new Vehicle
        {
            GarageId = currentTenant.GarageId,
            CustomerId = fields.CustomerId,
            PlateNumber = normalizedPlate,
            PlateCountry = normalizedCountry,
            Make = fields.Make,
            Model = fields.Model,
            Year = fields.Year,
            Color = fields.Color,
            Vin = fields.Vin,
            Engine = fields.Engine,
            EngineCode = fields.EngineCode,
            Transmission = fields.Transmission,
            Drivetrain = fields.Drivetrain,
            FuelType = fields.FuelType,
            CurrentMileage = fields.CurrentMileage,
        };

        var inserted = await vehicles.InsertAsync(vehicle, ct);
        return VehicleMutationResult.Ok(inserted, duplicates);
    }

    /// <summary>Returns null if the vehicle is not found/cross-tenant.</summary>
    public async Task<VehicleMutationResult?> UpdateAsync(Guid vehicleId, UpdateVehicleFields fields, CancellationToken ct = default)
    {
        RequestValidation.EnsureRole(currentTenant, RoleSets.FrontDesk, "Vehicle.Update");
        ValidateVehicle(fields.PlateNumber, fields.PlateCountry, fields.Make, fields.Model, fields.Year, fields.CurrentMileage);
        ValidateVehicleDetails(fields.Color, fields.Vin, fields.Engine, fields.EngineCode, fields.Transmission, fields.Drivetrain, fields.FuelType);

        var existing = await vehicles.FindByIdAsync(vehicleId, ct);
        if (existing is null)
        {
            return null;
        }

        TenantGuard.EnsureOwned(existing.GarageId, currentTenant);

        var normalizedPlate = NormalizePlateNumber(fields.PlateNumber);
        var normalizedCountry = NormalizePlateCountry(fields.PlateCountry);

        var duplicates = await vehiclesRead.FindDuplicatePlateCandidatesAsync(
            normalizedPlate, normalizedCountry, excludeVehicleId: vehicleId, ct);

        await vehicles.UpdateAsync(
            vehicleId, normalizedPlate, normalizedCountry, fields.Make, fields.Model,
            fields.Year, fields.Color, fields.Vin, fields.Engine, fields.EngineCode,
            fields.Transmission, fields.Drivetrain, fields.FuelType, fields.CurrentMileage, ct);

        var updated = await vehicles.FindByIdAsync(vehicleId, ct);
        return VehicleMutationResult.Ok(updated!, duplicates);
    }

    /// <summary>Returns null if not found/cross-tenant. Throws RolePermissionException if
    /// the current role isn't owner (final decisions contract D1: soft-delete is Owner-only).
    /// The role check runs first: it depends only on the caller.</summary>
    public async Task<VehicleSoftDeleteResult?> SoftDeleteAsync(Guid vehicleId, CancellationToken ct = default)
    {
        RequestValidation.EnsureRole(currentTenant, RoleSets.OwnerOnly, "Vehicle.SoftDelete");

        var existing = await vehicles.FindByIdAsync(vehicleId, ct);
        if (existing is null)
        {
            return null;
        }

        TenantGuard.EnsureOwned(existing.GarageId, currentTenant);

        var hadOpenJobs = await vehiclesRead.HasOpenJobsAsync(vehicleId, ct);
        await vehicles.SoftDeleteAsync(vehicleId, currentTenant.UserId, ct);
        return new VehicleSoftDeleteResult(hadOpenJobs);
    }

    /// <summary>D4: a mechanic may read a vehicle only when it is on a job assigned to them;
    /// otherwise null (404), so existence is not revealed. Other roles unaffected.</summary>
    public async Task<Vehicle?> GetByIdAsync(Guid vehicleId, CancellationToken ct = default)
    {
        var vehicle = await vehiclesRead.FindByIdAsync(vehicleId, ct);
        return vehicle is null || !await accessScope.CanAccessVehicleAsync(vehicleId, ct) ? null : vehicle;
    }

    /// <summary>403 for a mechanic (D4: customer data, including a customer's vehicle list).</summary>
    public Task<IReadOnlyList<Vehicle>> ListByCustomerAsync(Guid customerId, CancellationToken ct = default)
    {
        RequestValidation.EnsureRole(currentTenant, RoleSets.NonMechanic, "Customer.View");
        return vehiclesRead.ListByCustomerAsync(customerId, ct);
    }

    /// <summary>Live pre-submit duplicate check (API surface §4) -- the same
    /// normalization + query path CreateAsync/UpdateAsync use internally, exposed
    /// directly so the frontend can flag a likely duplicate while the user is still
    /// typing, before the form is submitted. D4: 403 for a mechanic (each match names a
    /// customer); every other role keeps it.</summary>
    public Task<IReadOnlyList<DuplicateVehicleMatch>> CheckDuplicatePlateAsync(
        string plateNumber, string plateCountry, Guid? excludeVehicleId, CancellationToken ct = default)
    {
        RequestValidation.EnsureRole(currentTenant, RoleSets.NonMechanic, "Vehicle.CheckDuplicatePlate");
        return vehiclesRead.FindDuplicatePlateCandidatesAsync(
            NormalizePlateNumber(plateNumber ?? string.Empty), NormalizePlateCountry(plateCountry ?? string.Empty), excludeVehicleId, ct);
    }
}
