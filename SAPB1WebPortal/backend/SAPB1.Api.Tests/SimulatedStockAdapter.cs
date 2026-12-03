using System.Collections.Concurrent;
using SAPB1.Api.Services.Ppc.Execution;

namespace SAPB1.Api.Tests;

/// <summary>
/// Stands in for the SAP stock adapter in tests. It records what would have been posted and never contacts SAP.
/// <see cref="Accept"/> makes it answer as if SAP booked the document; <see cref="FailWith"/> makes it refuse, like a SAP outage.
/// </summary>
public sealed class SimulatedStockAdapter : IStockPostingAdapter
{
    private int _documents;
    public ConcurrentQueue<StockPosting> Postings { get; } = new();
    public bool Accept { get; set; }
    public string? FailWith { get; set; }

    public void Reset()
    {
        Postings.Clear();
        Accept = false;
        FailWith = null;
        _documents = 0;
    }

    public Task<StockPostingResult> PostAsync(StockPosting posting, CancellationToken ct = default)
    {
        if (FailWith is not null) throw new InvalidOperationException(FailWith);
        Postings.Enqueue(posting);
        return Task.FromResult(Accept ? new StockPostingResult(true, $"SIM-{Interlocked.Increment(ref _documents)}") : new StockPostingResult(false, null));
    }
}
