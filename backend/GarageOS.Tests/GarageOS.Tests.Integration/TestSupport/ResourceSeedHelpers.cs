using Microsoft.EntityFrameworkCore;
using GarageOS.Domain.Common;
using GarageOS.Domain.Entities;
using GarageOS.Infrastructure.Data;

namespace GarageOS.Tests.Integration.TestSupport;

/// <summary>Shared seed helpers for the WP-3 tenant-isolation test suite (brief §14).
/// Each method opens its own short-lived AppDbContext (writes are never filtered — only
/// queries are — so a throwaway FakeCurrentTenant is fine for inserts) and returns the
/// persisted entity, keeping the 12 per-resource test files small.</summary>
public static class ResourceSeedHelpers
{
    public static async Task<Customer> SeedCustomerAsync(IntegrationTestFixture fixture, Guid garageId)
    {
        await using var db = fixture.CreateAppDbContext(new FakeCurrentTenant { GarageId = garageId });
        var customer = new Customer { GarageId = garageId, FirstName = "Seed", LastName = "Customer", Phone = "+961 70 000 000" };
        db.Customers.Add(customer);
        await db.SaveChangesAsync();
        return customer;
    }

    public static async Task<Vehicle> SeedVehicleAsync(IntegrationTestFixture fixture, Guid garageId, Guid customerId)
    {
        await using var db = fixture.CreateAppDbContext(new FakeCurrentTenant { GarageId = garageId });
        var vehicle = new Vehicle
        {
            GarageId = garageId,
            CustomerId = customerId,
            PlateNumber = $"T{Guid.NewGuid():N}"[..8].ToUpperInvariant(), // P2-WP2: kept normalized (uppercase) -- real writes always normalize plates before storing (VehicleManagementService), so seeded fixtures should reflect realistic stored data too.
            Make = "Seed",
            Model = "Vehicle",
        };
        db.Vehicles.Add(vehicle);
        await db.SaveChangesAsync();
        return vehicle;
    }

    public static async Task<User> SeedUserAsync(IntegrationTestFixture fixture, Guid garageId, string role = "mechanic")
    {
        await using var db = fixture.CreateAppDbContext(new FakeCurrentTenant { GarageId = garageId });
        var user = new User
        {
            GarageId = garageId,
            Email = $"seed+{Guid.NewGuid():N}@example.test",
            PasswordHash = "test-only-not-a-real-hash",
            Name = "Seed User",
            Role = role,
        };
        db.Users.Add(user);
        await db.SaveChangesAsync();
        return user;
    }

    /// <summary>Seeds a full customer + vehicle + user + job chain for one garage. Defaults
    /// to Job's own entity default status ("checked_in") to preserve every pre-existing
    /// caller's behavior unchanged; P2-WP5 QA-remediation (BLOCKER B1) callers that need an
    /// activated Job (to create/transition a RepairTask or JobPart through the real service,
    /// which now gates on Job.Status) pass <paramref name="status"/> explicitly -- see
    /// RepairTasksApiTests/JobPartsApiTests.</summary>
    public static async Task<Job> SeedJobAsync(IntegrationTestFixture fixture, Guid garageId, string status = JobStatuses.CheckedIn)
    {
        var customer = await SeedCustomerAsync(fixture, garageId);
        var vehicle = await SeedVehicleAsync(fixture, garageId, customer.Id);
        var user = await SeedUserAsync(fixture, garageId, "owner");

        await using var db = fixture.CreateAppDbContext(new FakeCurrentTenant { GarageId = garageId });
        var job = new Job
        {
            GarageId = garageId,
            JobNumber = $"J-{Guid.NewGuid():N}"[..10],
            CustomerId = customer.Id,
            VehicleId = vehicle.Id,
            CreatedBy = user.Id,
            Status = status,
        };
        db.Jobs.Add(job);
        await db.SaveChangesAsync();
        return job;
    }

    /// <summary>D3: sets <paramref name="mechanicId"/> as the job's primary (or secondary)
    /// mechanic, so that mechanic's scoped reads/actions on the job are allowed.</summary>
    public static async Task AssignMechanicAsync(
        IntegrationTestFixture fixture, Guid garageId, Guid jobId, Guid mechanicId, bool secondary = false)
    {
        await using var db = fixture.CreateAppDbContext(new FakeCurrentTenant { GarageId = garageId });
        var job = await db.Jobs.SingleAsync(j => j.Id == jobId);
        if (secondary) job.SecondaryMechanicId = mechanicId; else job.PrimaryMechanicId = mechanicId;
        await db.SaveChangesAsync();
    }

    public static async Task<Estimate> SeedEstimateAsync(IntegrationTestFixture fixture, Guid garageId, Guid jobId)
    {
        await using var db = fixture.CreateAppDbContext(new FakeCurrentTenant { GarageId = garageId });
        var estimate = new Estimate { GarageId = garageId, JobId = jobId };
        db.Estimates.Add(estimate);
        await db.SaveChangesAsync();
        return estimate;
    }

    public static async Task<RepairTask> SeedRepairTaskAsync(
        IntegrationTestFixture fixture, Guid garageId, Guid jobId, Guid? assignedMechanicId = null, string status = "pending")
    {
        await using var db = fixture.CreateAppDbContext(new FakeCurrentTenant { GarageId = garageId });
        var task = new RepairTask
        {
            GarageId = garageId,
            JobId = jobId,
            Name = "Seed repair task",
            AssignedMechanicId = assignedMechanicId,
            Status = status,
        };
        db.RepairTasks.Add(task);
        await db.SaveChangesAsync();
        return task;
    }

    public static async Task<JobPart> SeedJobPartAsync(
        IntegrationTestFixture fixture, Guid garageId, Guid jobId, string status = "needed")
    {
        await using var db = fixture.CreateAppDbContext(new FakeCurrentTenant { GarageId = garageId });
        var part = new JobPart
        {
            GarageId = garageId,
            JobId = jobId,
            Name = "Seed job part",
            Quantity = 1,
            UnitCost = 10m,
            UnitPrice = 20m,
            Status = status,
        };
        db.JobParts.Add(part);
        await db.SaveChangesAsync();
        return part;
    }

    public static async Task<Invoice> SeedInvoiceAsync(IntegrationTestFixture fixture, Guid garageId, Guid jobId)
    {
        await using var db = fixture.CreateAppDbContext(new FakeCurrentTenant { GarageId = garageId });
        var invoice = new Invoice
        {
            GarageId = garageId,
            JobId = jobId,
            InvoiceNumber = $"INV-{Guid.NewGuid():N}"[..10],
            Status = "unpaid",
            Subtotal = 100m,
            Total = 100m,
        };
        db.Invoices.Add(invoice);
        await db.SaveChangesAsync();
        return invoice;
    }
}
