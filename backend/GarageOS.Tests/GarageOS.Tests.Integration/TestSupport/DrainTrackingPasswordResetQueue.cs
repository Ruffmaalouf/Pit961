using System.Runtime.CompilerServices;
using GarageOS.Application.Abstractions;

namespace GarageOS.Tests.Integration.TestSupport;

/// <summary>
/// Test-only decorator over the real password-reset queue that lets a test await "the background
/// consumer has fully processed everything enqueued so far" instead of sleeping for a fixed time.
/// The consumer loop is <c>await foreach (var item in queue.ReadAllAsync())</c>, so the point at
/// which it asks for the NEXT item is exactly when it has finished the previous one; this wrapper
/// counts those moments. The wrapped queue's behaviour is otherwise unchanged.
/// </summary>
public sealed class DrainTrackingPasswordResetQueue(IPasswordResetRequestQueue inner) : IPasswordResetRequestQueue
{
    private int _enqueued;
    private int _finished;

    public bool TryEnqueue(string email, string? requestedByIp)
    {
        var accepted = inner.TryEnqueue(email, requestedByIp);
        if (accepted)
        {
            Interlocked.Increment(ref _enqueued);
        }
        return accepted;
    }

    public async IAsyncEnumerable<PasswordResetQueueItem> ReadAllAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var item in inner.ReadAllAsync(ct))
        {
            yield return item;
            // Only reached when the consumer comes back for more, i.e. it finished this item.
            Interlocked.Increment(ref _finished);
        }
    }

    /// <summary>Completes once every item accepted so far has been fully processed by the consumer.
    /// Throws <see cref="TimeoutException"/> if the consumer is not running or stalls.</summary>
    public async Task WaitForDrainAsync(TimeSpan? timeout = null)
    {
        var deadline = DateTimeOffset.UtcNow + (timeout ?? TimeSpan.FromSeconds(15));
        while (Volatile.Read(ref _finished) < Volatile.Read(ref _enqueued))
        {
            if (DateTimeOffset.UtcNow > deadline)
            {
                throw new TimeoutException(
                    $"Password-reset queue did not drain: {_finished} of {_enqueued} item(s) were processed by the background consumer.");
            }
            await Task.Delay(10);
        }
    }
}
