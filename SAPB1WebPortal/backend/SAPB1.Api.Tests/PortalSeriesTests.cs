using System.Data;
using System.Reflection;
using Dapper;
using SAPB1.Api.Auth;
using SAPB1.Api.Controllers;
using SAPB1.Api.Services.Series;
using SAPB1.Api.Services.SapWrites;
using Xunit;

namespace SAPB1.Api.Tests;

/// <summary>Portal numbering series: configuration rules, safe allocation, and the SAP-versus-portal boundary. Portal tables only; nothing reaches SAP.</summary>
[Collection("api")]
public class PortalSeriesTests : IDisposable
{
    private readonly PpcApi _api = new();
    public void Dispose() => _api.Dispose();

    private static PortalSeriesInput Bom(string code = "BOM26", string prefix = "BOM", int start = 1, int? end = null, int length = 6, bool isDefault = false) =>
        new() { DocType = "portal.bom", SeriesCode = code, SeriesName = $"BOM {code}", Prefix = prefix, Separator = "-", StartNumber = start, EndNumber = end, NumberLength = length, IsDefault = isDefault };

    private async Task<string?> Allocate(PortalSeriesService s, string company = "TEST", Func<string, Task<bool>>? taken = null)
    {
        using var db = _api.OpenPortalDb(); db.Open(); using var tx = db.BeginTransaction();
        var n = await s.TryAllocateAsync(db, tx, company, "tester", "portal.bom", taken);
        tx.Commit();
        return n;
    }

    [Fact]
    public async Task A_series_can_be_created_and_the_first_one_becomes_the_default()
    {
        var s = _api.NewSeries();
        var created = await s.CreateAsync(Bom());
        Assert.True(created.IsDefault); Assert.True(created.IsActive);
        Assert.Equal("BOM-000001", created.Preview);
    }

    [Fact]
    public async Task Allocation_gives_consecutive_numbers_and_the_preview_follows_the_counter()
    {
        var s = _api.NewSeries();
        var created = await s.CreateAsync(Bom(start: 100));
        Assert.Equal("BOM-000100", await Allocate(s));
        Assert.Equal("BOM-000101", await Allocate(s));
        Assert.Equal("BOM-000102", (await s.GetAsync(created.Id)).Preview);
    }

    [Fact]
    public async Task Without_an_active_default_nothing_is_allocated_so_the_built_in_numbering_stays()
    {
        Assert.Null(await Allocate(_api.NewSeries("NOSERIES")));
    }

    [Fact]
    public async Task Concurrent_allocations_never_hand_out_the_same_number()
    {
        var s = _api.NewSeries();
        await s.CreateAsync(Bom());
        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => Allocate(s))));
        Assert.Equal(20, results.Distinct().Count());
        Assert.Equal(Enumerable.Range(1, 20).Select(i => $"BOM-{i:D6}").OrderBy(x => x), results.OrderBy(x => x!));
    }

    [Fact]
    public async Task A_second_series_with_the_same_code_is_refused()
    {
        var s = _api.NewSeries();
        await s.CreateAsync(Bom());
        await Assert.ThrowsAsync<DuplicateRecordException>(() => s.CreateAsync(Bom(prefix: "ZZ")));
    }

    [Fact]
    public async Task Two_series_with_overlapping_numbers_under_one_prefix_are_refused()
    {
        var s = _api.NewSeries();
        await s.CreateAsync(Bom("A", start: 1, end: 100));
        await Assert.ThrowsAsync<DuplicateRecordException>(() => s.CreateAsync(Bom("B", start: 50, end: 200)));
        var ok = await s.CreateAsync(Bom("C", start: 101, end: 200));
        Assert.False(ok.IsDefault);
    }

    [Fact]
    public async Task Setting_a_default_leaves_exactly_one_default_and_a_stale_edit_is_refused()
    {
        var s = _api.NewSeries();
        var a = await s.CreateAsync(Bom("A", "A", end: 9999));
        var b = await s.CreateAsync(Bom("B", "B"));
        await s.SetDefaultAsync(b.Id, b.Version);
        Assert.Single((await s.ListAsync(new PortalSeriesQuery { DocType = "portal.bom" })).Where(x => x.IsDefault));
        Assert.True((await s.GetAsync(b.Id)).IsDefault);
        await Assert.ThrowsAsync<DuplicateRecordException>(() => s.SetDefaultAsync(a.Id, a.Version - 1));
    }

    [Fact]
    public async Task An_inactive_series_is_not_allocated_from_and_cannot_be_the_default()
    {
        var s = _api.NewSeries();
        var a = await s.CreateAsync(Bom());
        var off = await s.SetActiveAsync(a.Id, false, a.Version);
        Assert.False(off.IsDefault);
        Assert.Null(await Allocate(s));
        await Assert.ThrowsAsync<WriteValidationException>(() => s.SetDefaultAsync(a.Id, off.Version));
    }

    [Fact]
    public async Task A_series_past_its_ending_number_refuses_and_the_failure_is_audited()
    {
        var s = _api.NewSeries();
        var a = await s.CreateAsync(Bom(end: 2));
        Assert.Equal("BOM-000001", await Allocate(s));
        Assert.Equal("BOM-000002", await Allocate(s));
        await Assert.ThrowsAsync<WriteValidationException>(() => Allocate(s));
        var audit = await s.AuditAsync(a.Id);
        Assert.Contains(audit, x => x.Action == "AllocationFailed" && !x.Succeeded);
        Assert.Equal(2, audit.Count(x => x.Action == "Allocated"));
    }

    [Fact]
    public async Task A_number_already_held_by_another_record_is_skipped()
    {
        var s = _api.NewSeries();
        await s.CreateAsync(Bom());
        Assert.Equal("BOM-000002", await Allocate(s, taken: c => Task.FromResult(c == "BOM-000001")));
    }

    [Fact]
    public async Task A_series_is_private_to_its_company()
    {
        await _api.NewSeries("TEST").CreateAsync(Bom());
        Assert.Null(await Allocate(_api.NewSeries("OTHER"), "OTHER"));
        Assert.Empty(await _api.NewSeries("OTHER").ListAsync(new PortalSeriesQuery()));
    }

    [Fact]
    public async Task A_series_outside_its_effective_dates_is_not_used()
    {
        var s = _api.NewSeries();   // the test clock is 2026-11-30
        var future = Bom(); future.EffectiveFrom = new DateTime(2027, 4, 1);
        await s.CreateAsync(future);
        Assert.Null(await Allocate(s));
    }

    [Fact]
    public async Task Once_numbers_are_issued_the_format_is_frozen()
    {
        var s = _api.NewSeries();
        var a = await s.CreateAsync(Bom());
        await Allocate(s);
        var edit = Bom(prefix: "NEW"); edit.Version = (await s.GetAsync(a.Id)).Version; edit.NextNumber = 2;
        await Assert.ThrowsAnyAsync<Exception>(() => s.UpdateAsync(a.Id, edit));
    }

    [Theory]
    [InlineData("portal.work-order")]
    [InlineData("purchase.orders")]
    [InlineData("nonsense")]
    public async Task Only_configurable_portal_document_types_can_have_a_series(string docType)
    {
        var i = Bom(); i.DocType = docType;
        await Assert.ThrowsAsync<WriteValidationException>(() => _api.NewSeries().CreateAsync(i));
    }

    [Fact]
    public void The_catalog_never_claims_a_portal_document_is_a_SAP_series_or_the_reverse()
    {
        Assert.All(SeriesCatalog.All.Where(t => t.Source == "SAP"), t => { Assert.False(t.Configurable); Assert.NotNull(t.SapObjectCode); });
        Assert.All(SeriesCatalog.All.Where(t => t.Source == "Portal"), t => Assert.Null(t.SapObjectCode));
        Assert.Equal(new[] { "portal.bom" }, SeriesCatalog.All.Where(t => t.Configurable).Select(t => t.Code));
    }

    [Fact]
    public void Every_series_action_is_guarded_by_its_own_permission()
    {
        var expected = new Dictionary<string, string>
        {
            ["Types"] = "Series.View", ["SapSeries"] = "Series.View", ["List"] = "Series.View", ["Get"] = "Series.View", ["Create"] = "Series.Create", ["Update"] = "Series.Edit",
            ["Active"] = "Series.Activate", ["Default"] = "Series.SetDefault", ["Preview"] = "Series.View", ["Audit"] = "Series.View"
        };
        foreach (var (method, permission) in expected)
        {
            var m = typeof(SeriesController).GetMethod(method)!;
            var attr = m.GetCustomAttributes().OfType<RequirePermissionAttribute>().Single();
            var fields = typeof(RequirePermissionAttribute).GetFields(BindingFlags.NonPublic | BindingFlags.Instance);
            string F(string n) => (string)fields.Single(f => f.Name == n).GetValue(attr)!;
            Assert.Equal(permission, $"{F("_module")}.{F("_action")}");
        }
    }

    [Fact]
    public async Task Allocation_rolls_back_with_a_failed_document_so_no_number_is_burned_on_a_failed_create()
    {
        var s = _api.NewSeries();
        var a = await s.CreateAsync(Bom());
        using (var db = _api.OpenPortalDb())
        {
            db.Open(); using var tx = db.BeginTransaction();
            await s.TryAllocateAsync(db, tx, "TEST", "tester", "portal.bom");
            tx.Rollback();
        }
        Assert.Equal("BOM-000001", (await s.GetAsync(a.Id)).Preview);
    }
}
