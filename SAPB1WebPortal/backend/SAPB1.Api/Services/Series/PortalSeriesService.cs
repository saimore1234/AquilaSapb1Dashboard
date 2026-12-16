using System.Data;
using System.Text.RegularExpressions;
using Dapper;
using SAPB1.Api.Interfaces;
using SAPB1.Api.Services.SapWrites;

namespace SAPB1.Api.Services.Series;

public interface IPortalSeriesService
{
    Task<List<PortalSeriesDto>> ListAsync(PortalSeriesQuery query, CancellationToken ct = default);
    Task<PortalSeriesDto> GetAsync(int id, CancellationToken ct = default);
    Task<PortalSeriesDto> CreateAsync(PortalSeriesInput input, CancellationToken ct = default);
    Task<PortalSeriesDto> UpdateAsync(int id, PortalSeriesInput input, CancellationToken ct = default);
    Task<PortalSeriesDto> SetActiveAsync(int id, bool active, int version, CancellationToken ct = default);
    Task<PortalSeriesDto> SetDefaultAsync(int id, int version, CancellationToken ct = default);
    SeriesPreviewDto Preview(PortalSeriesInput input);
    Task<List<SeriesAuditDto>> AuditAsync(int? seriesId, CancellationToken ct = default);
    /// <summary>
    /// Hands out the next number of the company's default series for a document type, inside the caller's transaction: if the document
    /// is not saved the allocation rolls back with it, so no number is lost or reused. Null when no active default series applies today
    /// (the caller then keeps its own numbering). <paramref name="taken"/> lets the caller skip a number that another record already holds.
    /// </summary>
    Task<string?> TryAllocateAsync(IDbConnection db, IDbTransaction tx, string company, string user, string docType, Func<string, Task<bool>>? taken = null);
}

/// <summary>Portal-owned numbering series (PpcNumberSeries). Never touches SAP.</summary>
public class PortalSeriesService : IPortalSeriesService
{
    private static readonly Regex Code = new(@"^[A-Za-z0-9][A-Za-z0-9_-]{0,19}$", RegexOptions.Compiled);
    private static readonly Regex PrefixText = new(@"^[A-Za-z0-9_/.\-]{0,20}$", RegexOptions.Compiled);
    private static readonly string[] Separators = { "", "-", "/", ".", "_" };
    private const int MaxAttempts = 50;

    private readonly IPortalConnectionFactory _portal;
    private readonly IAuditLogService _audit;
    private readonly ICompanyContext _ctx;
    private readonly TimeProvider _clock;

    public PortalSeriesService(IPortalConnectionFactory portal, IAuditLogService audit, ICompanyContext ctx, TimeProvider? clock = null)
    { _portal = portal; _audit = audit; _ctx = ctx; _clock = clock ?? TimeProvider.System; }

    private DateTime Today => _clock.GetLocalNow().Date;
    private string Company => _ctx.CompanyCode;
    private string User => string.IsNullOrWhiteSpace(_ctx.Username) ? "system" : _ctx.Username;

    private const string Columns = @"Id, CompanyCode, DocType, SeriesCode, SeriesName, BranchCode, Prefix, Separator, StartNumber, NextNumber, EndNumber, NumberLength, FinancialYear,
        CAST(IsDefault AS bit) AS IsDefault, CAST(IsActive AS bit) AS IsActive, EffectiveFrom, EffectiveTo, Remarks, CreatedBy, CreatedAt, UpdatedBy, UpdatedAt, Version";

    // ------------------------------------------------------------------ reading

    public async Task<List<PortalSeriesDto>> ListAsync(PortalSeriesQuery q, CancellationToken ct = default)
    {
        using var db = _portal.CreateConnection();
        var like = string.IsNullOrWhiteSpace(q.Search) ? null : "%" + Regex.Replace(q.Search.Trim(), @"[\[%_]", "[$0]") + "%";
        return (await db.QueryAsync<PortalSeriesDto>(new CommandDefinition($@"SELECT {Columns} FROM dbo.PpcNumberSeries
            WHERE CompanyCode = @company AND (@docType IS NULL OR DocType = @docType) AND (@active IS NULL OR IsActive = @active)
              AND (@like IS NULL OR SeriesCode LIKE @like OR SeriesName LIKE @like OR Prefix LIKE @like)
            ORDER BY DocType, IsDefault DESC, SeriesCode", new { company = Company, docType = q.DocType, active = q.Active, like }, cancellationToken: ct))).ToList();
    }

    public async Task<PortalSeriesDto> GetAsync(int id, CancellationToken ct = default)
    {
        using var db = _portal.CreateConnection();
        return await Find(db, null, id) ?? throw new KeyNotFoundException("Series not found.");
    }

    private async Task<PortalSeriesDto?> Find(IDbConnection db, IDbTransaction? tx, int id) =>
        await db.QueryFirstOrDefaultAsync<PortalSeriesDto>($"SELECT {Columns} FROM dbo.PpcNumberSeries WHERE Id = @id AND CompanyCode = @company", new { id, company = Company }, tx);

    public async Task<List<SeriesAuditDto>> AuditAsync(int? seriesId, CancellationToken ct = default)
    {
        using var db = _portal.CreateConnection();
        return (await db.QueryAsync<SeriesAuditDto>(new CommandDefinition(@"SELECT TOP 500 Id, SeriesId, DocType, Action, Detail, CAST(Succeeded AS bit) AS Succeeded, UserName, At
            FROM dbo.PpcNumberSeriesAudit WHERE CompanyCode = @company AND (@seriesId IS NULL OR SeriesId = @seriesId) ORDER BY Id DESC", new { company = Company, seriesId }, cancellationToken: ct))).ToList();
    }

    // ------------------------------------------------------------------ validation

    private static (string Prefix, string Separator) Format(PortalSeriesInput i) => ((i.Prefix ?? "").Trim(), i.Separator ?? "-");

    private static List<string> Check(PortalSeriesInput i, bool creating)
    {
        var errors = new List<string>();
        var type = SeriesCatalog.Find(i.DocType);
        if (type is null) errors.Add("Choose a document type.");
        else if (!type.Configurable) errors.Add($"{type.Label} is not numbered by a portal series. {type.Note}");
        if (creating && !Code.IsMatch(i.SeriesCode?.Trim() ?? "")) errors.Add("Series code is required: letters, numbers, '-' and '_', up to 20 characters.");
        if (string.IsNullOrWhiteSpace(i.SeriesName)) errors.Add("Series name is required.");
        else if (i.SeriesName.Trim().Length > 100) errors.Add("Series name can be at most 100 characters.");
        var (prefix, separator) = Format(i);
        if (!PrefixText.IsMatch(prefix)) errors.Add("Prefix can have letters, numbers and - _ / . only, up to 20 characters.");
        if (!Separators.Contains(separator)) errors.Add("Separator must be empty, '-', '/', '.' or '_'.");
        if (i.StartNumber < 0) errors.Add("Starting number cannot be negative.");
        if (i.NumberLength is < 1 or > 12) errors.Add("Number length must be between 1 and 12.");
        var next = i.NextNumber ?? i.StartNumber;
        if (next < i.StartNumber) errors.Add("Next number cannot be below the starting number.");
        if (i.EndNumber is int end && end < next) errors.Add("Ending number cannot be below the next number.");
        if (i.NumberLength is >= 1 and <= 12)
        {
            var largest = (long)Math.Pow(10, i.NumberLength) - 1;
            if (i.EndNumber is int e && e > largest) errors.Add($"Ending number {e} does not fit in {i.NumberLength} digits.");
            if (next > largest) errors.Add($"Next number {next} does not fit in {i.NumberLength} digits.");
        }
        if (i.EffectiveFrom is not null && i.EffectiveTo is not null && i.EffectiveTo.Value.Date < i.EffectiveFrom.Value.Date) errors.Add("Effective to cannot be before effective from.");
        if (i.BranchCode?.Trim().Length > 20) errors.Add("Branch can be at most 20 characters.");
        if (i.FinancialYear?.Trim().Length > 12) errors.Add("Financial year can be at most 12 characters.");
        if (i.Remarks?.Trim().Length > 300) errors.Add("Remarks can be at most 300 characters.");
        return errors;
    }

    public SeriesPreviewDto Preview(PortalSeriesInput input)
    {
        var (prefix, separator) = Format(input);
        var length = input.NumberLength is >= 1 and <= 12 ? input.NumberLength : 6;
        var text = SeriesCatalog.Format(prefix, separator, input.NextNumber ?? input.StartNumber, length);
        return new SeriesPreviewDto { Preview = text, Warning = "An illustration of the portal's own numbering. SAP documents are numbered by SAP, not by this series." };
    }

    /// <summary>Two series of one type must never be able to hand out the same number: the same prefix and separator may not have overlapping number ranges.</summary>
    private async Task EnsureNoOverlapAsync(IDbConnection db, IDbTransaction tx, string docType, string prefix, string separator, int start, int? end, int? exceptId)
    {
        var others = await db.QueryAsync<(int Id, string SeriesCode, int StartNumber, int? EndNumber)>(@"SELECT Id, SeriesCode, StartNumber, EndNumber FROM dbo.PpcNumberSeries
            WHERE CompanyCode = @company AND DocType = @docType AND Prefix = @prefix AND Separator = @separator AND (@exceptId IS NULL OR Id <> @exceptId)",
            new { company = Company, docType, prefix, separator, exceptId }, tx);
        foreach (var o in others)
        {
            var overlap = start <= (o.EndNumber ?? int.MaxValue) && o.StartNumber <= (end ?? int.MaxValue);
            if (overlap) throw new DuplicateRecordException($"Series {o.SeriesCode} already uses the prefix '{prefix}' with an overlapping number range, so both could give the same number.");
        }
    }

    // ------------------------------------------------------------------ writing

    private async Task<T> Write<T>(Func<IDbConnection, IDbTransaction, Task<T>> work)
    {
        using var db = _portal.CreateConnection();
        db.Open();
        using var tx = db.BeginTransaction();
        // one writer per company at a time: the checks (duplicate, overlap, one default) and the change are then one atomic step
        var got = await db.ExecuteScalarAsync<int>("DECLARE @r int; EXEC @r = sp_getapplock @Resource = @resource, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 10000; SELECT @r;", new { resource = "series:" + Company }, tx);
        if (got < 0) throw new DuplicateRecordException("Another series change is being saved. Try again in a moment.");
        var result = await work(db, tx);
        tx.Commit();
        return result;
    }

    private Task Log(IDbConnection db, IDbTransaction? tx, int? seriesId, string docType, string action, string? detail, bool ok = true, string? company = null, string? user = null) =>
        db.ExecuteAsync(@"INSERT INTO dbo.PpcNumberSeriesAudit (CompanyCode, SeriesId, DocType, Action, Detail, Succeeded, UserName) VALUES (@company, @seriesId, @docType, @action, @detail, @ok, @user)",
            new { company = company ?? Company, seriesId, docType, action, detail = detail is { Length: > 500 } ? detail[..500] : detail, ok, user = user ?? User }, tx);

    public Task<PortalSeriesDto> CreateAsync(PortalSeriesInput i, CancellationToken ct = default)
    {
        var errors = Check(i, creating: true);
        if (errors.Count > 0) throw new WriteValidationException(errors);
        var (prefix, separator) = Format(i);
        var code = i.SeriesCode.Trim();
        return Write(async (db, tx) =>
        {
            if (await db.ExecuteScalarAsync<bool>("SELECT CASE WHEN EXISTS (SELECT 1 FROM dbo.PpcNumberSeries WHERE CompanyCode = @company AND DocType = @DocType AND SeriesCode = @code) THEN 1 ELSE 0 END", new { company = Company, i.DocType, code }, tx))
                throw new DuplicateRecordException($"A series with code '{code}' already exists for this document type.");
            await EnsureNoOverlapAsync(db, tx, i.DocType, prefix, separator, i.StartNumber, i.EndNumber, null);
            var first = !await db.ExecuteScalarAsync<bool>("SELECT CASE WHEN EXISTS (SELECT 1 FROM dbo.PpcNumberSeries WHERE CompanyCode = @company AND DocType = @DocType AND IsDefault = 1) THEN 1 ELSE 0 END", new { company = Company, i.DocType }, tx);
            var makeDefault = i.IsDefault || first;
            if (makeDefault) await db.ExecuteAsync("UPDATE dbo.PpcNumberSeries SET IsDefault = 0, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME(), Version = Version + 1 WHERE CompanyCode = @company AND DocType = @DocType AND IsDefault = 1", new { company = Company, i.DocType, user = User }, tx);
            var id = await db.ExecuteScalarAsync<int>(@"INSERT INTO dbo.PpcNumberSeries (CompanyCode, DocType, SeriesCode, SeriesName, BranchCode, Prefix, Separator, StartNumber, NextNumber, EndNumber, NumberLength, FinancialYear, IsDefault, IsActive, EffectiveFrom, EffectiveTo, Remarks, CreatedBy)
                VALUES (@company, @DocType, @code, @name, @branch, @prefix, @separator, @StartNumber, @next, @EndNumber, @NumberLength, @fy, @makeDefault, 1, @EffectiveFrom, @EffectiveTo, @remarks, @user); SELECT CAST(SCOPE_IDENTITY() AS INT);",
                new { company = Company, i.DocType, code, name = i.SeriesName.Trim(), branch = Blank(i.BranchCode), prefix, separator, i.StartNumber, next = i.NextNumber ?? i.StartNumber, i.EndNumber, i.NumberLength,
                      fy = Blank(i.FinancialYear), makeDefault, i.EffectiveFrom, i.EffectiveTo, remarks = Blank(i.Remarks), user = User }, tx);
            await Log(db, tx, id, i.DocType, "Created", $"{code} '{i.SeriesName.Trim()}': {SeriesCatalog.Format(prefix, separator, i.NextNumber ?? i.StartNumber, i.NumberLength)}{(makeDefault ? ", default" : "")}");
            await _audit.LogAsync(Company, null, "Series:Create", true, $"{i.DocType} series {code}");
            return (await Find(db, tx, id))!;
        });
    }

    public Task<PortalSeriesDto> UpdateAsync(int id, PortalSeriesInput i, CancellationToken ct = default)
    {
        return Write(async (db, tx) =>
        {
            var cur = await Find(db, tx, id) ?? throw new KeyNotFoundException("Series not found.");
            if (cur.Version != i.Version) throw new DuplicateRecordException("This series was changed by someone else. Reload it and try again.");
            i.DocType = cur.DocType; i.SeriesCode = cur.SeriesCode; i.NextNumber ??= cur.NextNumber;
            var errors = Check(i, creating: false);
            // once a number has been handed out the format is fixed, so no document number can ever change meaning
            var (prefix, separator) = Format(i);
            if (cur.InUse && (prefix != cur.Prefix || separator != cur.Separator || i.NumberLength != cur.NumberLength || i.StartNumber != cur.StartNumber))
                errors.Add("Numbers have already been issued from this series, so its prefix, separator, length and starting number can no longer change. Create a new series instead.");
            var next = i.NextNumber ?? cur.NextNumber;
            if (next < cur.NextNumber) errors.Add($"Next number can only move forward (it is {cur.NextNumber}); going back could repeat a number.");
            if (errors.Count > 0) throw new WriteValidationException(errors);
            i.NextNumber = next;
            await EnsureNoOverlapAsync(db, tx, cur.DocType, prefix, separator, i.StartNumber, i.EndNumber, id);
            await db.ExecuteAsync(@"UPDATE dbo.PpcNumberSeries SET SeriesName = @name, BranchCode = @branch, Prefix = @prefix, Separator = @separator, StartNumber = @StartNumber, NextNumber = @next, EndNumber = @EndNumber, NumberLength = @NumberLength,
                    FinancialYear = @fy, EffectiveFrom = @EffectiveFrom, EffectiveTo = @EffectiveTo, Remarks = @remarks, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME(), Version = Version + 1 WHERE Id = @id AND CompanyCode = @company",
                new { id, company = Company, name = i.SeriesName.Trim(), branch = Blank(i.BranchCode), prefix, separator, i.StartNumber, next, i.EndNumber, i.NumberLength, fy = Blank(i.FinancialYear), i.EffectiveFrom, i.EffectiveTo, remarks = Blank(i.Remarks), user = User }, tx);
            await Log(db, tx, id, cur.DocType, "Updated", $"{cur.SeriesCode}: next {next}, end {(i.EndNumber?.ToString() ?? "none")}");
            await _audit.LogAsync(Company, null, "Series:Update", true, $"{cur.DocType} series {cur.SeriesCode}");
            return (await Find(db, tx, id))!;
        });
    }

    public Task<PortalSeriesDto> SetActiveAsync(int id, bool active, int version, CancellationToken ct = default) => Write(async (db, tx) =>
    {
        var cur = await Find(db, tx, id) ?? throw new KeyNotFoundException("Series not found.");
        if (cur.Version != version) throw new DuplicateRecordException("This series was changed by someone else. Reload it and try again.");
        if (cur.IsActive == active) return cur;
        // a deactivated series cannot stay the default: documents would be offered a series they cannot use
        await db.ExecuteAsync("UPDATE dbo.PpcNumberSeries SET IsActive = @active, IsDefault = CASE WHEN @active = 0 THEN 0 ELSE IsDefault END, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME(), Version = Version + 1 WHERE Id = @id AND CompanyCode = @company",
            new { id, company = Company, active, user = User }, tx);
        await Log(db, tx, id, cur.DocType, active ? "Activated" : "Deactivated", cur.SeriesCode + (!active && cur.IsDefault ? " (it was the default; there is now none)" : ""));
        await _audit.LogAsync(Company, null, active ? "Series:Activate" : "Series:Deactivate", true, $"{cur.DocType} series {cur.SeriesCode}");
        return (await Find(db, tx, id))!;
    });

    public Task<PortalSeriesDto> SetDefaultAsync(int id, int version, CancellationToken ct = default) => Write(async (db, tx) =>
    {
        var cur = await Find(db, tx, id) ?? throw new KeyNotFoundException("Series not found.");
        if (cur.Version != version) throw new DuplicateRecordException("This series was changed by someone else. Reload it and try again.");
        if (!cur.IsActive) throw new WriteValidationException("An inactive series cannot be the default. Activate it first.");
        if (cur.EffectiveTo is DateTime to && to.Date < Today) throw new WriteValidationException("This series has expired, so it cannot be the default.");
        if (cur.IsDefault) return cur;
        await db.ExecuteAsync("UPDATE dbo.PpcNumberSeries SET IsDefault = 0, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME(), Version = Version + 1 WHERE CompanyCode = @company AND DocType = @DocType AND IsDefault = 1", new { company = Company, cur.DocType, user = User }, tx);
        await db.ExecuteAsync("UPDATE dbo.PpcNumberSeries SET IsDefault = 1, UpdatedBy = @user, UpdatedAt = SYSUTCDATETIME(), Version = Version + 1 WHERE Id = @id AND CompanyCode = @company", new { id, company = Company, user = User }, tx);
        await Log(db, tx, id, cur.DocType, "DefaultSet", cur.SeriesCode);
        await _audit.LogAsync(Company, null, "Series:SetDefault", true, $"{cur.DocType} series {cur.SeriesCode}");
        return (await Find(db, tx, id))!;
    });

    private static string? Blank(string? v) => string.IsNullOrWhiteSpace(v) ? null : v.Trim();

    // ------------------------------------------------------------------ allocation

    /// <summary>A failed allocation is recorded on its own connection: the caller's transaction is about to be rolled back with the failed document, and the audit must survive that.</summary>
    private async Task LogFailureAsync(int seriesId, string docType, string detail, string company, string user)
    {
        try
        {
            using var db = _portal.CreateConnection();
            db.Open();
            await Log(db, null, seriesId, docType, "AllocationFailed", detail, ok: false, company: company, user: user);
        }
        catch { /* the audit must never hide the real error */ }
    }

    public async Task<string?> TryAllocateAsync(IDbConnection db, IDbTransaction tx, string company, string user, string docType, Func<string, Task<bool>>? taken = null)
    {
        var today = Today;
        var series = await db.QueryFirstOrDefaultAsync<PortalSeriesDto>($@"SELECT {Columns} FROM dbo.PpcNumberSeries
            WHERE CompanyCode = @company AND DocType = @docType AND IsDefault = 1 AND IsActive = 1
              AND (EffectiveFrom IS NULL OR EffectiveFrom <= @today) AND (EffectiveTo IS NULL OR EffectiveTo >= @today)", new { company, docType, today }, tx);
        if (series is null) return null;

        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            // one atomic statement: read, check the ceiling and move forward together, so two callers can never receive the same number
            var number = await db.QueryFirstOrDefaultAsync<int?>(@"UPDATE dbo.PpcNumberSeries SET NextNumber = NextNumber + 1
                OUTPUT deleted.NextNumber WHERE Id = @id AND IsActive = 1 AND (EndNumber IS NULL OR NextNumber <= EndNumber)", new { id = series.Id }, tx);
            if (number is null)
            {
                await LogFailureAsync(series.Id, docType, $"{series.SeriesCode} has reached its ending number {series.EndNumber}.", company, user);
                await _audit.LogAsync(company, null, "Series:AllocFailed", false, $"{docType} series {series.SeriesCode} is exhausted");
                throw new WriteValidationException($"Series {series.SeriesCode} has no numbers left (ending number {series.EndNumber}). Extend it or set another series as the default.");
            }
            var text = SeriesCatalog.Format(series.Prefix, series.Separator, number.Value, series.NumberLength);
            if (text.Length > 50) throw new WriteValidationException("The number is longer than the document code allows. Shorten the prefix or the number length.");
            if (taken is not null && await taken(text)) continue;   // another record already holds it (for example a number issued before this series existed)
            await Log(db, tx, series.Id, docType, "Allocated", text, company: company, user: user);
            return text;
        }
        await LogFailureAsync(series.Id, docType, $"{MaxAttempts} numbers in a row were already taken.", company, user);
        throw new WriteValidationException($"Series {series.SeriesCode}: the next {MaxAttempts} numbers are already used by other records. Move its next number forward.");
    }
}
