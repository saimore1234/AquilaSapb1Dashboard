using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace SAPB1.Api.Tests;

/// <summary>Over-planning, plan states and MRP proposals, over the same made-up factory (sales order 100 has 20 FG open).</summary>
[Collection("api")]
public sealed class PpcProposalTests : IClassFixture<PpcApi>
{
    private readonly PpcApi _api;

    public PpcProposalTests(PpcApi api)
    {
        _api = api;
        _api.PlansMissing = false;
        _api.ClearPlans();
    }

    private static async Task<JsonElement> Data(Task<HttpResponseMessage> call, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var response = await call;
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"{(int)response.StatusCode}: {body}");
        if (body.Length == 0) return default;
        var root = JsonDocument.Parse(body).RootElement.Clone();
        return root.TryGetProperty("data", out var data) ? data : root;
    }

    private HttpClient Admin => _api.Client();

    private static object Plan(decimal quantity, int version = 0, string name = "P") =>
        new { name, periodFrom = "2026-11-30", periodTo = "2027-01-31", version, lines = new[] { new { soDocEntry = 1, soLineNum = 0, quantity } } };

    private async Task<(int Id, int Version)> Create(decimal quantity)
    {
        var d = await Data(Admin.PostAsJsonAsync("/api/ppc/plans", Plan(quantity)));
        return (d.GetProperty("id").GetInt32(), d.GetProperty("version").GetInt32());
    }

    private async Task<int> Move(int id, int version, string to, string? reason = null) =>
        (await Data(Admin.PutAsJsonAsync($"/api/ppc/plans/{id}/status", new { to, version, reason }))).GetProperty("version").GetInt32();

    // ------------------------------------------------------------------ over-planning
    [Fact]
    public async Task A_sales_order_line_cannot_be_planned_beyond_what_is_open_over_all_plans()
    {
        var (first, v) = await Create(15);

        var refused = await Admin.PostAsJsonAsync("/api/ppc/plans", Plan(6));
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Contains("only 5 is left to plan", await refused.Content.ReadAsStringAsync());

        var (second, _) = await Create(5);                                              // exactly the remainder
        await Data(Admin.PostAsJsonAsync("/api/ppc/plans", Plan(0.5m)), HttpStatusCode.Conflict);
        await Data(Admin.PutAsJsonAsync($"/api/ppc/plans/{first}", Plan(15, v)));       // a plan does not count against itself
        Assert.NotEqual(first, second);
    }

    [Fact]
    public async Task Cancelling_a_plan_frees_its_quantity()
    {
        var (id, v) = await Create(20);

        await Move(id, v, "Cancelled", "customer postponed");

        await Create(20);
    }

    [Fact]
    public async Task Two_planners_saving_at_once_cannot_both_take_the_whole_quantity()
    {
        var calls = Enumerable.Range(0, 6).Select(_ => Admin.PostAsJsonAsync("/api/ppc/plans", Plan(20))).ToArray();

        var results = await Task.WhenAll(calls);

        Assert.Equal(1, results.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.All(results.Where(r => r.StatusCode != HttpStatusCode.OK), r => Assert.Equal(HttpStatusCode.Conflict, r.StatusCode));
    }

    [Fact]
    public async Task Rejecting_and_cancelling_need_a_reason_and_a_closed_plan_stays_closed()
    {
        var (id, v) = await Create(1);
        v = await Move(id, v, "Planning");
        await Data(Admin.PutAsJsonAsync($"/api/ppc/plans/{id}/status", new { to = "Cancelled", version = v }), HttpStatusCode.BadRequest);
        v = await Move(id, v, "Review");
        await Data(Admin.PutAsJsonAsync($"/api/ppc/plans/{id}/status", new { to = "Planning", version = v }), HttpStatusCode.BadRequest);
        v = await Move(id, v, "Planning", "wrong quantity");
        v = await Move(id, v, "Review");
        v = await Move(id, v, "Approved");
        v = await Move(id, v, "Closed");

        await Data(Admin.PutAsJsonAsync($"/api/ppc/plans/{id}/status", new { to = "Planning", version = v }), HttpStatusCode.Conflict);
        var plan = await Data(Admin.GetAsync($"/api/ppc/plans/{id}"));
        Assert.Equal($"PP-{id:D6}", plan.GetProperty("number").GetString());
        Assert.Contains(plan.GetProperty("history").EnumerateArray(), h => h.GetProperty("detail").GetString() == "Review -> Planning: wrong quantity");
    }

    // ------------------------------------------------------------------ saved runs and proposals
    /// <summary>100 FG of manual demand: FG, SUB, RM1 and RM2 are all short.</summary>
    private async Task<object> ShortRun()
    {
        var plan = await Data(Admin.PostAsJsonAsync("/api/ppc/plans", new
        {
            name = "Forecast", periodFrom = "2026-11-30", periodTo = "2027-01-31",
            lines = new[] { new { itemCode = "FG", warehouse = "W1", quantity = 100, requiredDate = "2026-12-30" } }
        }));
        return new { planId = plan.GetProperty("id").GetInt32() };
    }

    private async Task<int> Save(object mrp, string key) => (await Data(Admin.PostAsJsonAsync("/api/ppc/runs", new { requestKey = key, mrp }))).GetInt32();

    private async Task<Dictionary<string, JsonElement>> Proposals(int run) =>
        (await Data(Admin.GetAsync($"/api/ppc/proposals?runId={run}"))).GetProperty("items").EnumerateArray().ToDictionary(p => p.GetProperty("itemCode").GetString()!, p => p.Clone());

    private async Task<JsonElement> Decide(JsonElement proposal, string to, string? note = null, bool acceptDuplicate = false, HttpStatusCode expected = HttpStatusCode.OK, string role = "Administrator") =>
        await Data(_api.Client(role).PutAsJsonAsync($"/api/ppc/proposals/{proposal.GetProperty("id").GetInt32()}/status",
            new { to, version = proposal.GetProperty("version").GetInt32(), note, acceptDuplicate }), expected);

    [Fact]
    public async Task Saving_keeps_one_proposal_per_short_material_with_figures_the_server_calculated()
    {
        var mrp = await ShortRun();

        var run = await Save(mrp, "key-1");

        var p = await Proposals(run);
        Assert.Equal(new[] { "FG", "RM1", "RM2", "SUB" }, p.Keys.Order());
        Assert.Equal(("Make", 72m, 72m, "Proposed"), (p["FG"].GetProperty("action").GetString(), p["FG"].GetProperty("netRequirement").GetDecimal(), p["FG"].GetProperty("quantity").GetDecimal(), p["FG"].GetProperty("status").GetString()));
        Assert.Equal(("Buy", 58m, "Vendor One"), (p["RM1"].GetProperty("action").GetString(), p["RM1"].GetProperty("quantity").GetDecimal(), p["RM1"].GetProperty("vendorName").GetString()));
        var history = (await Data(Admin.GetAsync("/api/ppc/runs"))).GetProperty("items")[0];
        Assert.Equal((4, 4, 4), (history.GetProperty("shortLines").GetInt32(), history.GetProperty("proposals").GetInt32(), history.GetProperty("awaiting").GetInt32()));
    }

    [Fact]
    public async Task The_same_save_sent_twice_is_stored_once()
    {
        var mrp = await ShortRun();

        var runs = await Task.WhenAll(Save(mrp, "same-key"), Save(mrp, "same-key"), Save(mrp, "same-key"));

        Assert.Single(runs.Distinct());
        Assert.Equal(1, (await Data(Admin.GetAsync("/api/ppc/runs"))).GetProperty("totalCount").GetInt32());
        Assert.Equal(4, (await Data(Admin.GetAsync("/api/ppc/proposals"))).GetProperty("totalCount").GetInt32());
    }

    [Fact]
    public async Task A_later_run_supersedes_undecided_proposals_and_keeps_decided_ones()
    {
        var mrp = await ShortRun();
        var first = await Save(mrp, "a");
        await Decide((await Proposals(first))["RM1"], "Approved");

        var second = await Save(mrp, "b");

        var old = await Proposals(first);
        Assert.Equal(("Approved", "Superseded"), (old["RM1"].GetProperty("status").GetString(), old["RM2"].GetProperty("status").GetString()));
        var again = (await Proposals(second))["RM1"];
        Assert.Equal(58m, again.GetProperty("alreadyApproved").GetDecimal());
        // approving the same material again needs the approver to say it is additional
        await Decide(again, "Approved", expected: HttpStatusCode.Conflict);
        Assert.Equal("Approved", (await Decide(again, "Approved", acceptDuplicate: true)).GetProperty("status").GetString());
    }

    [Fact]
    public async Task Review_and_approval_follow_the_rules()
    {
        var p = await Proposals(await Save(await ShortRun(), "r"));
        var url = $"/api/ppc/proposals/{p["RM1"].GetProperty("id").GetInt32()}";
        var planner = _api.Client("Planner");

        await Data(planner.PutAsJsonAsync(url, new { quantity = 581, version = 1 }), HttpStatusCode.BadRequest);   // over ten times
        await Data(planner.PutAsJsonAsync(url, new { quantity = 0, version = 1 }), HttpStatusCode.BadRequest);
        await Data(planner.PutAsJsonAsync(url, new { quantity = 60, warehouse = "NOPE", version = 1 }), HttpStatusCode.BadRequest);
        var revised = await Data(planner.PutAsJsonAsync(url, new { quantity = 60, requiredDate = "2026-12-28", version = 1 }));
        Assert.Equal((60m, 58m), (revised.GetProperty("quantity").GetDecimal(), revised.GetProperty("netRequirement").GetDecimal()));
        await Data(planner.PutAsJsonAsync(url, new { quantity = 61, version = 1 }), HttpStatusCode.Conflict);      // stale

        await Decide(revised, "Approved", role: "Planner", expected: HttpStatusCode.Forbidden);
        await Decide(revised, "Rejected", expected: HttpStatusCode.BadRequest);                                    // no reason
        await Decide(revised, "Handled", expected: HttpStatusCode.Conflict);                                       // not approved yet
        var approved = await Decide(revised, "Approved");
        await Data(planner.PutAsJsonAsync(url, new { quantity = 70, version = approved.GetProperty("version").GetInt32() }), HttpStatusCode.Conflict);
        var handled = await Decide(approved, "Handled", note: "ordered", role: "Planner");
        Assert.Equal(("Handled", "ordered"), (handled.GetProperty("status").GetString(), handled.GetProperty("decisionNote").GetString()));
    }

    [Fact]
    public async Task Proposals_are_private_to_their_company_and_closed_to_viewers_and_salesperson_logins()
    {
        var run = await Save(await ShortRun(), "c");
        var one = (await Proposals(run))["FG"];
        var other = _api.Client("Administrator", "AOPL_TEST");

        Assert.Equal(0, (await Data(other.GetAsync("/api/ppc/proposals"))).GetProperty("totalCount").GetInt32());
        Assert.Equal(0, (await Data(other.GetAsync("/api/ppc/runs"))).GetProperty("totalCount").GetInt32());
        await Data(other.PutAsJsonAsync($"/api/ppc/proposals/{one.GetProperty("id").GetInt32()}/status", new { to = "Approved", version = 1 }), HttpStatusCode.NotFound);
        await Data(_api.Client("Viewer").GetAsync("/api/ppc/proposals"));
        await Data(_api.Client("Viewer").PostAsJsonAsync("/api/ppc/runs", new { requestKey = "v", mrp = new { planId = 1 } }), HttpStatusCode.Forbidden);
        await Data(_api.Client("Sales").GetAsync("/api/ppc/proposals"), HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task A_run_with_nothing_short_is_not_saved_and_missing_tables_are_named()
    {
        var covered = new { lines = new[] { new { soDocEntry = 1, soLineNum = 0, quantity = 1 } } };
        await Data(Admin.PostAsJsonAsync("/api/ppc/runs", new { requestKey = "n", mrp = covered }), HttpStatusCode.BadRequest);
        await Data(Admin.PostAsJsonAsync("/api/ppc/runs", new { mrp = covered }), HttpStatusCode.BadRequest);

        _api.PlansMissing = true;
        var response = await Admin.GetAsync("/api/ppc/proposals");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains("016_PpcMrpProposals.sql", await response.Content.ReadAsStringAsync());
    }
}
