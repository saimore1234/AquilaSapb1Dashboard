using System.Data;
using Dapper;
using SAPB1.Api.Services.Ppc.Masters;

namespace SAPB1.Api.Services.Ppc.Execution;

/// <param name="CompletedQty">Good units made in this last report (0 when everything was already reported).</param>
/// <param name="ScrapQty">The part of the rejected units that is scrapped (cannot be reworked); never more than the rejected quantity.</param>
public record CompleteCardInput(string? RequestKey, int Version, decimal CompletedQty, decimal RejectedQty, decimal ScrapQty, DateTime? StartTime, DateTime? EndTime,
    string? OperatorName, string? Remarks, string? RejectionReason, string? Shift = null);

/// <summary>Completing a job card through its completion form: the last production report and the move to Completed, in one transaction.</summary>
public partial class ExecutionService
{
    public async Task<JobCard> CompleteCardAsync(string company, int id, CompleteCardInput input, string user, bool ownOnly = false)
    {
        var good = Quantity(input.CompletedQty, "Completed quantity", true);
        var rejected = Quantity(input.RejectedQty, "Rejected quantity", true);
        var scrap = Quantity(input.ScrapQty, "Scrap quantity", true);
        if (scrap > rejected) throw new ArgumentException("Scrap is part of the rejected units: it cannot be more than the rejected quantity.");
        var rejectionReason = Text(input.RejectionReason, "Rejection reason", 400);
        if (rejected > 0 && rejectionReason is null) throw new ArgumentException("Give the reason for the rejected units.");
        var remarks = Text(input.Remarks, "Remarks", 500);
        var key = Text(input.RequestKey, "Request key", 40) ?? throw new ArgumentException("A request key is needed, so that a repeated submission is stored once.");
        var now = _clock.GetUtcNow().UtcDateTime;
        var start = input.StartTime?.ToUniversalTime();
        var end = input.EndTime?.ToUniversalTime();
        if (end is { } e && e > now.AddMinutes(5)) throw new ArgumentException("The end time cannot be in the future.");
        if (start is { } s && end is { } e2 && e2 < s) throw new ArgumentException("The end time is before the start time.");

        return await Write(company, async (db, tx) =>
        {
            var card = await CardAsync(db, tx, company, id);
            if (ownOnly) OwnCard(card, user);
            // the same completion sent again (double click, retry): already done, nothing more is stored
            var stored = await db.ExecuteScalarAsync<int?>("SELECT JobCardId FROM dbo.PpcProductionReports WHERE CompanyCode = @company AND RequestKey = @key", new { company, key }, tx);
            if (stored is not null)
            {
                if (stored != id) throw new PpcConflictException("This request key was already used for a different report.");
                if (card.Status == "Completed") return card;
            }
            if (card.Status == "Completed" && input.Version != card.Version) return card.Version == input.Version + 1 ? card : throw new PpcConflictException("This job card is already completed.");
            if (card.Version != input.Version) throw new PpcConflictException("This job card was changed by someone else. Reload it.");
            if (card.Status is not ("InProgress" or "Paused")) throw new PpcConflictException($"The job card is {card.Status}; start it before completing it.");
            var order = await LoadAsync(db, tx, company, card.WorkOrderId);
            Executable(order);
            var step = order.Operations.First(o => o.Id == card.OperationRowId);
            var operatorName = Text(input.OperatorName, "Operator", 100) ?? card.OperatorName ?? throw new ArgumentException("Operator is required.");
            if (good + rejected > 0)
            {
                if (stored is null)
                {
                    await ActiveWorkstationAsync(db, tx, company, card.WorkstationId);
                    var total = good + rejected;
                    if (total > card.RemainingQty) throw new PpcConflictException($"The job card has only {Q(card.RemainingQty)} units left.");
                    if (total > step.PendingQty) throw new PpcConflictException($"Step {step.Sequence} has only {Q(step.PendingQty)} units available from the step before it.");
                    await ActiveUserAsync(db, tx, operatorName, "Operator");
                    await OperatorAllowedAsync(db, tx, company, card.WorkstationId, operatorName);
                    var date = (end ?? now).Date;
                    await InsertReportAsync(db, tx, company, key, order.Id, step.Id, id, good, rejected, date, operatorName, remarks, user, Text(input.Shift, "Shift", 50));
                    await db.ExecuteAsync("UPDATE dbo.PpcProductionReports SET ScrapQty = @scrap, RejectionReason = @rejectionReason WHERE CompanyCode = @company AND RequestKey = @key",
                        new { scrap, rejectionReason, company, key }, tx);
                }
            }
            else if (card.GoodQty + card.RejectedQty <= 0) throw new PpcConflictException("Nothing has been produced on this job card. Enter the completed or rejected quantity, or cancel the card.");
            await JobCardExecution.EnsureConsumedAsync(db, tx, _sap, company, order, id);
            if (step.QualityCheck)
            {
                var latest = await QualityService.LatestForOperationAsync(db, tx, company, order.Id, step.Id);
                if (latest != "Passed") throw new PpcConflictException($"Step {step.Sequence} needs a passed quality inspection before the job card can be completed.{(latest == "Failed" ? " The latest inspection failed." : "")}");
            }
            await db.ExecuteAsync(@"UPDATE dbo.PpcJobCards SET Status = 'Completed', CompletedAt = SYSUTCDATETIME(), ActualStart = ISNULL(@start, StartedAt), ActualEnd = ISNULL(@end, SYSUTCDATETIME()),
                    CompletionRemarks = @remarks, Version = Version + 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME() WHERE CompanyCode = @company AND Id = @id",
                new { start, end, remarks, user, company, id }, tx);
            await TimeLogAsync(db, tx, company, id, "Completed", card.OperatorName, null);
            await MasterDb.LogAsync(db, tx, company, "jobcards", id, "Status",
                $"{card.Status} -> Completed: completed {Q(good)}, rejected {Q(rejected)}, scrap {Q(scrap)}{(rejectionReason is null ? "" : $" ({rejectionReason})")}, operator {operatorName}", user);
            return await CardAsync(db, tx, company, id);
        });
    }
}
