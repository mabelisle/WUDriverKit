using System.Diagnostics;

namespace WUDriverKit.Catalog;

/// <summary>Spaces outgoing searches across all checks and keeps a server cooldown between checks.</summary>
internal sealed class CatalogSearchPacer(TimeSpan interval)
{
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly object _gate = new();
    private TimeSpan _nextSearch;

    internal async Task WaitAsync(CancellationToken cancel)
    {
        while (true)
        {
            cancel.ThrowIfCancellationRequested();
            TimeSpan remaining;
            lock (_gate)
            {
                var now = _clock.Elapsed;
                remaining = _nextSearch - now;
                if (remaining <= TimeSpan.Zero)
                {
                    _nextSearch = now + interval;
                    return;
                }
            }
            await Task.Delay(remaining, cancel);
        }
    }

    internal void Defer(TimeSpan delay)
    {
        lock (_gate)
        {
            var resume = _clock.Elapsed + delay;
            if (resume > _nextSearch) _nextSearch = resume;
        }
    }
}
