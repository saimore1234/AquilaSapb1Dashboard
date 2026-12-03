using System.Collections.Concurrent;
using SAPB1.Api.Interfaces;
using SAPB1.Api.Services.Ppc.Execution;

namespace SAPB1.Api.Tests;

/// <summary>
/// Stands in for the SAP Service Layer in tests: remembers the Inventory Transfers it "made" by reference, so the duplicate check can be tested,
/// and can refuse (business error) or not answer (timeout). Nothing reaches SAP.
/// </summary>
public sealed class FakeTransferPoster : IInventoryTransferPoster
{
    private int _next = 7000;
    public bool Enabled { get; set; }
    /// <summary>SAP refuses the next posts with this message.</summary>
    public string? RefuseWith { get; set; }
    /// <summary>The next posts time out; with <see cref="MadeBeforeTimeout"/> SAP had already made the document when the answer was lost.</summary>
    public bool TimeOut { get; set; }
    public bool MadeBeforeTimeout { get; set; }
    public ConcurrentDictionary<string, (SapTransferRef Ref, SapTransferDocument Doc)> Made { get; } = new();
    public ConcurrentQueue<string> Calls { get; } = new();

    public void Reset()
    {
        Enabled = false;
        RefuseWith = null;
        TimeOut = MadeBeforeTimeout = false;
        Made.Clear();
        Calls.Clear();
    }

    public string? DisabledReason(string company) => Enabled ? null : "SAP posting of inventory transfers is switched off (test).";

    public Task<SapTransferRef?> FindAsync(string company, string reference, CancellationToken ct = default)
    {
        Calls.Enqueue("find " + reference);
        return Task.FromResult(Made.TryGetValue(reference, out var m) ? m.Ref : null);
    }

    public Task<SapTransferRef> PostAsync(string company, SapTransferDocument document, CancellationToken ct = default)
    {
        Calls.Enqueue("post " + document.Reference);
        if (RefuseWith is not null) throw new SapServiceLayerBusinessException(RefuseWith);
        var made = new SapTransferRef(Interlocked.Increment(ref _next), _next + 100000);
        if (TimeOut)
        {
            if (MadeBeforeTimeout) Made[document.Reference] = (made, document);
            throw new SapServiceLayerUnavailableException("SAP Business One did not answer (test).");
        }
        Made[document.Reference] = (made, document);
        return Task.FromResult(made);
    }
}
