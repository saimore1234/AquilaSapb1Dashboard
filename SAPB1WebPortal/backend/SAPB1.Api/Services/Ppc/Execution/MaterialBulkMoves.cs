namespace SAPB1.Api.Services.Ppc.Execution;

public record BulkMoveLine(string? ItemCode, decimal Quantity);
public record BulkMoveInput(string? RequestKey, string? MovementType, List<BulkMoveLine>? Lines, string? Reason);
public record BulkMoveFailure(string ItemCode, string Message);
public record BulkMoveResult(List<BulkMoveLine> Saved, List<BulkMoveFailure> Failed, MaterialView View);

/// <summary>
/// Issue or consume several components of a work order at once ("issue all in WIP", "consume all issued"). Every line goes through the same
/// rules as a single movement (operation readiness, never more than is in WIP or issued, stocked items only). Each line is stored once under
/// its own request key derived from the submission's key, so repeating the submission after a failure completes the missing lines and never
/// duplicates the ones already saved.
/// </summary>
public partial class MaterialService
{
    public async Task<BulkMoveResult> BulkMoveAsync(string company, int workOrderId, BulkMoveInput input, string user)
    {
        var key = Text(input.RequestKey, "Request key", 32) ?? throw new ArgumentException("A request key is needed, so that a repeated submission is stored once.");
        var type = input.MovementType is "Issue" or "Consumption" or "Return" ? input.MovementType : throw new ArgumentException("Bulk movements are Issue, Consumption or Return.");
        if (type == "Return" && string.IsNullOrWhiteSpace(input.Reason)) throw new ArgumentException("Give the reason for the return.");
        var lines = (input.Lines ?? new()).Where(l => l.Quantity > 0 && !string.IsNullOrWhiteSpace(l.ItemCode)).ToList();
        if (lines.Count == 0) throw new ArgumentException("Nothing to move: enter at least one quantity.");
        if (lines.GroupBy(l => l.ItemCode!.Trim().ToUpperInvariant()).Any(g => g.Count() > 1)) throw new ArgumentException("A component is listed twice.");
        var saved = new List<BulkMoveLine>();
        var failed = new List<BulkMoveFailure>();
        var n = 0;
        foreach (var line in lines)
        {
            n++;
            try
            {
                await MoveAsync(company, workOrderId, new MovementInput($"{key}:{n}", type, line.ItemCode, line.Quantity, null, null, null, null, null, input.Reason, null, null, AutoBatch: true), user);
                saved.Add(line);
            }
            catch (Exception ex) when (ex is ArgumentException or PpcConflictException or KeyNotFoundException)
            {
                failed.Add(new BulkMoveFailure(line.ItemCode!, ex.Message));
            }
        }
        return new BulkMoveResult(saved, failed, await ViewAsync(company, workOrderId));
    }
}
