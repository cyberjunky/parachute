using Microsoft.UI.Dispatching;

namespace Pbs.App.Services;

/// <summary>
/// The UI thread's SynchronizationContext. Like DispatcherQueueSynchronizationContext, but every
/// callback runs inside a catch: an exception escaping an <c>async void</c> event handler (which the
/// runtime re-throws on this context) is logged and shown instead of terminating the process.
/// </summary>
public sealed class SafeSynchronizationContext(DispatcherQueue queue) : SynchronizationContext
{
    /// <summary>Receives exceptions that escaped a callback.</summary>
    public static Action<Exception>? Unhandled { get; set; }

    public override void Post(SendOrPostCallback d, object? state)
    {
        ArgumentNullException.ThrowIfNull(d);
        queue.TryEnqueue(() => Invoke(d, state));
    }

    public override void Send(SendOrPostCallback d, object? state)
    {
        if (queue.HasThreadAccess) Invoke(d, state);
        else throw new NotSupportedException("Send to the UI thread is not supported; use Post.");
    }

    public override SynchronizationContext CreateCopy() => new SafeSynchronizationContext(queue);

    private static void Invoke(SendOrPostCallback d, object? state)
    {
        try
        {
            d(state);
        }
        catch (Exception ex)
        {
            CrashLog.Write("Handler", ex);
            try { Unhandled?.Invoke(ex); } catch (Exception) { }
        }
    }
}
