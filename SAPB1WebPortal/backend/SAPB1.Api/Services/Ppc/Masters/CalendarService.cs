using Dapper;

namespace SAPB1.Api.Services.Ppc.Masters;

public record AvailabilityDay(string Date, decimal Hours, string Reason);
public record Availability(bool Assignable, string? NotAssignableReason, List<AvailabilityDay> Days, decimal TotalHours);
public record WorkstationSummary(List<PpcCode> DefaultFor, List<RoutingUse> Routings, List<PpcCode> People, List<PpcCode> OpenJobCards, Availability Next14Days, string ProductionNote);

public class RoutingUse
{
    public int RoutingId { get; set; }
    public string Code { get; set; } = "";
    public int VersionNo { get; set; }
    public string Status { get; set; } = "";
    public int Sequence { get; set; }
    public string OperationCode { get; set; } = "";
    public string OperationName { get; set; } = "";
    public decimal SetupMinutes { get; set; }
    public decimal RunMinutes { get; set; }
}

/// <summary>
/// The working week, calendar exceptions and what they mean for one workstation. This is not a scheduler: it answers
/// "how many hours is this workstation available on each day".
/// </summary>
public class CalendarService
{
    private static readonly int[] DefaultWeek = { 1, 2, 3, 4, 5, 6 };
    private readonly MasterDb _db;
    private readonly TimeProvider _clock;

    public CalendarService(MasterDb db, TimeProvider clock)
    {
        _db = db;
        _clock = clock;
    }

    public Task<int[]> WeekAsync(string company) => _db.Run(async db =>
    {
        var text = await db.ExecuteScalarAsync<string?>("SELECT WorkingDays FROM dbo.PpcWorkingWeek WHERE CompanyCode = @company", new { company });
        return text is null ? DefaultWeek : text.Split(',').Select(int.Parse).ToArray();
    });

    public Task<int[]> SaveWeekAsync(string company, int[]? days, string user)
    {
        if (days is null || days.Length == 0 || days.Any(d => d is < 0 or > 6)) throw new ArgumentException("Choose at least one working day (0 = Sunday ... 6 = Saturday).");
        var clean = days.Distinct().OrderBy(d => d).ToArray();
        var text = string.Join(",", clean);
        return _db.Write(company, async (db, tx) =>
        {
            if (await db.ExecuteAsync("UPDATE dbo.PpcWorkingWeek SET WorkingDays = @text, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME() WHERE CompanyCode = @company", new { company, text, user }, tx) == 0)
                await db.ExecuteAsync("INSERT INTO dbo.PpcWorkingWeek (CompanyCode, WorkingDays, UpdatedBy) VALUES (@company, @text, @user)", new { company, text, user }, tx);
            await MasterDb.LogAsync(db, tx, company, "week", 0, "Edited", text, user);
            return clean;
        });
    }

    /// <summary>Why new work may not be put on this workstation, or null. Any later execution feature must use this.</summary>
    public static string? NotAssignable(string status) => status == "Active" ? null : $"The workstation is {status}.";

    public async Task<Availability> AvailabilityAsync(string company, int workstationId, DateTime? from, DateTime? to)
    {
        var start = (from ?? _clock.GetLocalNow().Date).Date;
        var end = (to ?? start.AddDays(13)).Date;
        if (end < start || (end - start).TotalDays > 92) throw new ArgumentException("Choose a period of at most three months.");
        var week = await WeekAsync(company);

        return await _db.Run(async db =>
        {
            var station = await db.QuerySingleOrDefaultAsync<(string Status, decimal? WorkingHours, decimal? ShiftHours)?>(
                              @"SELECT w.Status, w.WorkingHours, (SELECT s.WorkingHours FROM dbo.PpcShifts s WHERE s.Id = w.ShiftId) AS ShiftHours
                                FROM dbo.PpcWorkstations w WHERE w.CompanyCode = @company AND w.Id = @workstationId", new { company, workstationId })
                          ?? throw new KeyNotFoundException("Workstation not found.");
            var entries = (await db.QueryAsync<(string Name, string ExceptionType, DateTime DateFrom, DateTime DateTo)>(
                @"SELECT Name, ExceptionType, DateFrom, DateTo FROM dbo.PpcCalendarExceptions
                  WHERE CompanyCode = @company AND Status = 'Active' AND DateTo >= @start AND DateFrom <= @end AND (WorkstationId IS NULL OR WorkstationId = @workstationId)",
                new { company, workstationId, start, end })).ToList();

            // the workstation's own hours win over its shift's
            var normal = station.WorkingHours ?? station.ShiftHours ?? 0;
            var blocked = NotAssignable(station.Status);
            var days = new List<AvailabilityDay>();
            for (var day = start; day <= end; day = day.AddDays(1))
            {
                var on = entries.Where(e => e.DateFrom <= day && e.DateTo >= day).ToList();
                var off = on.FirstOrDefault(e => e.ExceptionType != "ExtraWorkingDay");
                var extra = on.Any(e => e.ExceptionType == "ExtraWorkingDay");
                var (hours, reason) =
                    blocked is not null ? (0m, blocked) :
                    off.Name is not null ? (0m, $"{off.ExceptionType}: {off.Name}") :
                    !extra && !week.Contains((int)day.DayOfWeek) ? (0m, "Non-working day") :
                    (normal, normal == 0 ? "No shift or working hours set" : extra ? "Extra working day" : "Working day");
                days.Add(new AvailabilityDay(day.ToString("yyyy-MM-dd"), hours, reason));
            }
            return new Availability(blocked is null, blocked, days, days.Sum(d => d.Hours));
        });
    }

    public async Task<WorkstationSummary> SummaryAsync(string company, int workstationId)
    {
        var availability = await AvailabilityAsync(company, workstationId, null, null); // also proves the workstation is this company's
        return await _db.Run(async db =>
        {
            var args = new { company, workstationId };
            var operations = (await db.QueryAsync<PpcCode>("SELECT Code, Name FROM dbo.PpcOperations WHERE CompanyCode = @company AND DefaultWorkstationId = @workstationId ORDER BY Code", args)).ToList();
            var routings = (await db.QueryAsync<RoutingUse>(@"SELECT r.Id AS RoutingId, r.Code, r.VersionNo, r.Status, o.Sequence, o.OperationCode, o.OperationName, o.SetupMinutes, o.RunMinutes
                FROM dbo.PpcRoutingOperations o JOIN dbo.PpcRoutings r ON r.Id = o.RoutingId
                WHERE r.CompanyCode = @company AND o.WorkstationId = @workstationId ORDER BY r.Code, r.VersionNo, o.Sequence", args)).ToList();
            var people = (await db.QueryAsync<PpcCode>("SELECT UserName AS Code, AssignmentRole AS Name FROM dbo.PpcOperators WHERE CompanyCode = @company AND WorkstationId = @workstationId AND Status = 'Active' ORDER BY UserName", args)).ToList();
            var cards = (await db.QueryAsync<PpcCode>(@"IF OBJECT_ID('dbo.PpcJobCards', 'U') IS NULL SELECT '' AS Code, '' AS Name WHERE 1 = 0
                ELSE SELECT 'JC-' + RIGHT('000000' + CAST(Id AS VARCHAR(10)), 6) AS Code, Status AS Name FROM dbo.PpcJobCards
                     WHERE CompanyCode = @company AND WorkstationId = @workstationId AND Status IN ('Draft','Released','InProgress','Paused') ORDER BY Id", args)).ToList();
            return new WorkstationSummary(operations, routings, people, cards, availability,
                "SAP production orders carry no workstation, so none are shown. Actual utilization is not measured yet.");
        });
    }
}
