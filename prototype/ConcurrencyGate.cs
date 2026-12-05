namespace NativeAssistantPrototype;

/// <summary>
/// A counting gate that lets at most a fixed number of jobs run at the same time.
///
/// The local engine embeds documents on this machine, so every import that runs at once
/// takes another core and another slice of RAM. The gate turns "run them all" into a
/// queue: the first <see cref="Limit"/> callers get a slot, the rest wait until one is
/// handed back.
///
/// The gate is deliberately separate from the ingestion service so the limit can be
/// verified on its own, without a running engine.
/// </summary>
internal sealed class ConcurrencyGate : IDisposable
{
    private readonly SemaphoreSlim semaphore;
    private readonly object gate = new();
    private int running;
    private int waiting;
    private bool disposed;

    public ConcurrencyGate(int limit)
    {
        if (limit < 1) throw new ArgumentOutOfRangeException(nameof(limit), "并发上限至少为 1。");
        Limit = limit;
        semaphore = new SemaphoreSlim(limit, limit);
    }

    /// <summary>How many jobs may run at the same time.</summary>
    public int Limit { get; }

    /// <summary>How many callers hold a slot right now.</summary>
    public int Running
    {
        get { lock (gate) return running; }
    }

    /// <summary>How many callers are waiting for a slot.</summary>
    public int Waiting
    {
        get { lock (gate) return waiting; }
    }

    /// <summary>
    /// Waits for a slot. Returns null when the wait was cancelled, which is the caller's
    /// signal that the job must not start.
    /// </summary>
    public async Task<IDisposable?> AcquireAsync(CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (disposed) return null;
            waiting++;
        }

        try
        {
            await semaphore.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            lock (gate)
            {
                waiting--;
            }
            return null;
        }
        catch (ObjectDisposedException)
        {
            lock (gate)
            {
                waiting--;
            }
            return null;
        }

        lock (gate)
        {
            waiting--;
            running++;
        }

        return new Slot(this);
    }

    private void Release()
    {
        lock (gate)
        {
            if (running > 0) running--;
        }
        try
        {
            semaphore.Release();
        }
        catch (ObjectDisposedException)
        {
            // The gate was disposed while a slot was held: nothing to hand back.
        }
        catch (SemaphoreFullException)
        {
            // More releases than acquisitions: the counters are already off, so ignore it.
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
        }
        semaphore.Dispose();
    }

    /// <summary>The handle a job holds while it runs. Releasing it frees the slot.</summary>
    private sealed class Slot : IDisposable
    {
        private ConcurrencyGate? owner;

        public Slot(ConcurrencyGate owner)
        {
            this.owner = owner;
        }

        public void Dispose()
        {
            var gate = Interlocked.Exchange(ref owner, null);
            gate?.Release();
        }
    }
}
