using System.Reflection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace GarageOS.Tests.Integration.TestSupport;

/// <summary>
/// A rendezvous point that releases every participant only once <c>participants</c> callers have
/// arrived. Used to make an HTTP-level race deterministic: both requests are forced to finish
/// their service-level read/validation (against the SAME pre-race row state) before either is
/// allowed to write, so exactly one write can win and the other MUST hit the real concurrency
/// guard. A missing participant fails loudly after <see cref="Timeout"/> instead of hanging.
/// </summary>
public sealed class RaceBarrier(int participants)
{
    private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _arrived;

    public static TimeSpan Timeout { get; } = TimeSpan.FromSeconds(20);

    public int Arrived => Volatile.Read(ref _arrived);

    public async Task ArriveAsync()
    {
        if (Interlocked.Increment(ref _arrived) >= participants)
        {
            _released.TrySetResult();
        }

        try
        {
            await _released.Task.WaitAsync(Timeout);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException(
                $"Race barrier timed out: only {Arrived} of {participants} requests reached the write step.");
        }
    }
}

/// <summary>
/// Decorates a DI-registered service so that one named async method first waits on a
/// <see cref="RaceBarrier"/> and then delegates to the REAL implementation. Everything else
/// passes straight through. Test-only; the production pipeline (controller -> service ->
/// repository -> PostgreSQL xmin/compare-and-swap) is untouched.
/// </summary>
public class BarrierDecorator<T> : DispatchProxy where T : class
{
    private T _inner = null!;
    private string _method = string.Empty;
    private RaceBarrier _barrier = null!;

    public static T Create(T inner, string method, RaceBarrier barrier)
    {
        var proxy = Create<T, BarrierDecorator<T>>();
        var decorator = (BarrierDecorator<T>)(object)proxy;
        decorator._inner = inner;
        decorator._method = method;
        decorator._barrier = barrier;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        ArgumentNullException.ThrowIfNull(targetMethod);
        if (targetMethod.Name != _method)
        {
            return Call(targetMethod, args);
        }

        var returnType = targetMethod.ReturnType;
        if (returnType == typeof(Task))
        {
            return GateAsync(targetMethod, args);
        }
        if (returnType.IsGenericType && returnType.GetGenericTypeDefinition() == typeof(Task<>))
        {
            return typeof(BarrierDecorator<T>)
                .GetMethod(nameof(GateAsyncOfT), BindingFlags.NonPublic | BindingFlags.Instance)!
                .MakeGenericMethod(returnType.GetGenericArguments()[0])
                .Invoke(this, [targetMethod, args]);
        }
        throw new InvalidOperationException($"{_method} is not an async method; cannot gate it.");
    }

    private object? Call(MethodInfo method, object?[]? args)
    {
        try
        {
            return method.Invoke(_inner, args);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            throw ex.InnerException;
        }
    }

    private async Task GateAsync(MethodInfo method, object?[]? args)
    {
        await _barrier.ArriveAsync();
        await (Task)Call(method, args)!;
    }

    private async Task<TResult> GateAsyncOfT<TResult>(MethodInfo method, object?[]? args)
    {
        await _barrier.ArriveAsync();
        return await (Task<TResult>)Call(method, args)!;
    }
}

public static class RaceHostExtensions
{
    /// <summary>A second host over the same database in which <typeparamref name="TService"/>'s
    /// <paramref name="method"/> waits on <paramref name="barrier"/> before running.</summary>
    public static WebApplicationFactory<Program> WithBarrier<TService>(
        this IntegrationTestFixture fixture, string method, RaceBarrier barrier) where TService : class =>
        fixture.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            var original = services.Single(d => d.ServiceType == typeof(TService));
            services.Remove(original);
            services.Add(new ServiceDescriptor(typeof(TService), sp =>
            {
                var inner = original.ImplementationFactory is not null
                    ? (TService)original.ImplementationFactory(sp)
                    : (TService)ActivatorUtilities.CreateInstance(sp, original.ImplementationType!);
                return BarrierDecorator<TService>.Create(inner, method, barrier);
            }, original.Lifetime));
        }));
}
