using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using SAPB1.Api.DTOs.Admin;
using Xunit;

namespace SAPB1.Api.Tests;

/// <summary>
/// Increment 3 through the real API and SQL. Salespersons: 2 and 45 active, 7 inactive (FakeSapDirectory). All addresses are made up;
/// mail can only reach the in-process fake SMTP server.
/// </summary>
[Collection("api")]
public sealed class NotificationRecipientTests : IDisposable
{
    private const string Root = "/api/admin/notifications";
    private const string One = "one@company-example.com", Two = "two@company-example.com", Left = "left@company-example.com",
        Boss = "boss@company-example.com", Admin = "it@company-example.com", Tester = "qa@company-example.com";
    private const string CustomerAddress = FakeSapDirectory.CustomerAddress, GmailCustomer = "shop.owner@gmail.com", Supplier = FakeSapDirectory.SupplierAddress;

    private readonly NotificationApi _api = new();
    private readonly HttpClient _admin;

    public NotificationRecipientTests()
    {
        _admin = _api.Client("Administrator");
        _api.Users.Clear();
        void User(int id, string name, string role, bool active = true, params int[] links)
        {
            _api.Users.Add(new UserListItemDto { Id = id, Username = name, RoleName = role, IsActive = active });
            if (links.Length > 0) _api.Links[id] = links.ToList();
        }
        User(2, "seller", "Sales", true, 2);
        User(3, "otherseller", "Sales", true, 45);
        User(4, "boss", "Manager");
        User(5, "gone", "Manager", false);
        User(6, "leftuser", "Sales", true, 7);
        User(7, "nomail", "Manager");

        Ok(_admin.PutAsJsonAsync("/api/admin/email-configuration/salespersons", new
        {
            items = new[] { new { slpCode = 2, email = One, enabled = true }, new { slpCode = 45, email = Two, enabled = true }, new { slpCode = 7, email = Left, enabled = true } }
        })).GetAwaiter().GetResult();
    }

    public void Dispose() => _api.Dispose();

    // ---- helpers ------------------------------------------------------------------------------

    private static async Task<JsonElement> Ok(Task<HttpResponseMessage> call)
    {
        var response = await call;
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{(int)response.StatusCode} {text}");
        using var doc = JsonDocument.Parse(text);
        return doc.RootElement.GetProperty("data").Clone();
    }

    private static async Task<string> Refused(Task<HttpResponseMessage> call, HttpStatusCode status = HttpStatusCode.BadRequest)
    {
        var response = await call;
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == status, $"expected {(int)status}, got {(int)response.StatusCode} {text}");
        return text;
    }

    private static object Entry(string type, string? value = null, string kind = "To", object? conditions = null) => new { kind, type, value, conditions };

    private static object Sample(object[] recipients, int? salespersonCode = 2, string eventId = "sales.invoice.created", string? customerEmail = null,
        string? supplierEmail = null, string? ownerEmail = null, Dictionary<string, string>? data = null) =>
        new { eventId, recipients, salespersonCode, customerEmail, supplierEmail, documentOwnerEmail = ownerEmail, data };

    private sealed record Line(string Kind, string Source, string? Name, string? Address, bool Eligible, string? Reason);

    private async Task<List<Line>> Resolve(object sample, HttpClient? client = null)
    {
        var data = await Ok((client ?? _admin).PostAsJsonAsync(Root + "/preview", sample));
        return data.GetProperty("recipients").EnumerateArray().Select(r => new Line(r.GetProperty("kind").GetString()!, r.GetProperty("source").GetString()!,
            r.GetProperty("name").GetString(), r.GetProperty("address").GetString(), r.GetProperty("eligible").GetBoolean(), r.GetProperty("reason").GetString())).ToList();
    }

    private static IEnumerable<string?> Eligible(IEnumerable<Line> lines) => lines.Where(l => l.Eligible).Select(l => l.Address).OrderBy(a => a);

    private static object Settings(bool customers = false, bool suppliers = false, bool typed = false, bool testSend = false, string? domains = null,
        string? tests = null, string? administrators = null, bool confirm = true) => new
        {
            allowCustomerEmails = customers, allowSupplierEmails = suppliers, allowTypedExternal = typed, allowTestSend = testSend,
            approvedDomains = domains, testRecipients = tests, administratorEmails = administrators, confirm
        };

    private static object Managers(params (int Code, string? Name, string? Email, bool Active)[] rows) =>
        new { items = rows.Select(r => new { slpCode = r.Code, managerName = r.Name, managerEmail = r.Email, active = r.Active }).ToArray() };

    private Task AddBossFor2() => Ok(_admin.PutAsJsonAsync(Root + "/managers", Managers((2, "Boss Person", Boss, true))));

    private Task AddUserEmails() => Ok(_admin.PutAsJsonAsync(Root + "/user-emails", new
    {
        items = new[]
        {
            new { username = "seller", email = One }, new { username = "otherseller", email = Two }, new { username = "boss", email = Boss },
            new { username = "gone", email = "gone@company-example.com" }, new { username = "leftuser", email = "former@company-example.com" }
        }
    }));

    // ---- resolution ---------------------------------------------------------------------------

    [Fact]
    public async Task Salesperson_manager_administrator_and_users_are_resolved_dynamically()
    {
        await AddBossFor2();
        await AddUserEmails();
        await Ok(_admin.PutAsJsonAsync(Root + "/settings", Settings(administrators: Admin)));

        var lines = await Resolve(Sample(new[] { Entry("AssignedSalesperson"), Entry("SalespersonManager", kind: "Cc"), Entry("PortalAdministrator", kind: "Bcc") }));
        Assert.Equal(new[] { Boss, Admin, One }.OrderBy(a => a), Eligible(lines));

        // the same rule resolves differently for another salesperson, and says why when there is nothing
        lines = await Resolve(Sample(new[] { Entry("AssignedSalesperson"), Entry("SalespersonManager") }, salespersonCode: 45));
        Assert.Equal(new[] { Two }, Eligible(lines));
        Assert.Contains(lines, l => l.Source == "SalespersonManager" && !l.Eligible && l.Reason!.Contains("No manager is mapped"));

        lines = await Resolve(Sample(new[] { Entry("AssignedSalesperson") }, salespersonCode: null));
        Assert.Contains("no salesperson", lines.Single().Reason);

        lines = await Resolve(Sample(new[] { Entry("Salesperson", "45") }, salespersonCode: null));
        Assert.Equal(new[] { Two }, Eligible(lines));
    }

    [Fact]
    public async Task Missing_or_switched_off_addresses_are_reported_not_guessed()
    {
        await Ok(_admin.PutAsJsonAsync("/api/admin/email-configuration/salespersons", new { items = new[] { new { slpCode = 2, email = "", enabled = false }, new { slpCode = 45, email = Two, enabled = false } } }));
        Assert.Contains("No notification email is mapped", (await Resolve(Sample(new[] { Entry("AssignedSalesperson") }))).Single().Reason);
        var off = (await Resolve(Sample(new[] { Entry("AssignedSalesperson") }, salespersonCode: 45))).Single();
        Assert.False(off.Eligible);
        Assert.Contains("switched off", off.Reason);
        Assert.Contains("No administrator email", (await Resolve(Sample(new[] { Entry("PortalAdministrator") }))).Single().Reason);
        Assert.Contains("document owner", (await Resolve(Sample(new[] { Entry("DocumentOwner") }))).Single().Reason);
    }

    [Fact]
    public async Task Role_and_user_recipients_respect_status_and_what_each_user_may_see()
    {
        await AddUserEmails();
        var sales = await Resolve(Sample(new[] { Entry("UsersWithRole", "Sales") }, salespersonCode: 2));
        Assert.Equal(new[] { One }, Eligible(sales));
        Assert.Contains(sales, l => l.Name == "otherseller" && l.Reason!.Contains("may not see"));
        Assert.Contains(sales, l => l.Name == "leftuser" && l.Reason!.Contains("inactive in SAP"));

        var managers = await Resolve(Sample(new[] { Entry("UsersWithRole", "Manager") }));
        Assert.Equal(new[] { Boss }, Eligible(managers));
        Assert.Contains(managers, l => l.Name == "gone" && l.Reason!.Contains("disabled"));
        Assert.Contains(managers, l => l.Name == "nomail" && l.Reason!.Contains("No email address"));

        // a message that is not about any salesperson never goes to a restricted user
        Assert.Empty(Eligible(await Resolve(Sample(new[] { Entry("SelectedUser", "seller") }, salespersonCode: null))));
        Assert.Equal(new[] { Boss }, Eligible(await Resolve(Sample(new[] { Entry("SelectedUser", "boss") }, salespersonCode: null))));
    }

    [Fact]
    public async Task One_address_gets_one_copy_with_the_most_direct_kind_and_recipient_conditions_apply()
    {
        await AddUserEmails();
        await Ok(_admin.PutAsJsonAsync(Root + "/settings", Settings(administrators: Boss)));
        var lines = await Resolve(Sample(new[] { Entry("PortalAdministrator", kind: "Bcc"), Entry("SelectedUser", "boss", "To"), Entry("UsersWithRole", "Manager", "Cc") }));
        var kept = lines.Single(l => l.Eligible);
        Assert.Equal("To", kept.Kind);
        Assert.Equal(2, lines.Count(l => l.Reason?.StartsWith("Duplicate") == true));

        var big = new { field = "TotalAmount", @operator = "GreaterThan", values = new[] { "1000" } };
        var entries = new[] { Entry("AssignedSalesperson", conditions: big) };
        Assert.Empty(Eligible(await Resolve(Sample(entries, data: new() { ["TotalAmount"] = "999" }))));
        Assert.Single(Eligible(await Resolve(Sample(entries, data: new() { ["TotalAmount"] = "1001" }))));
        Assert.Empty(Eligible(await Resolve(Sample(entries)))); // no value given: a sample value never satisfies a condition
    }

    // ---- inactive salespersons never receive anything ---------------------------------------------

    [Fact]
    public async Task An_inactive_salesperson_never_receives_by_any_route_even_with_every_switch_on()
    {
        await AddUserEmails();
        await Ok(_admin.PutAsJsonAsync(Root + "/settings", Settings(customers: true, suppliers: true, typed: true)));

        var lines = await Resolve(Sample(new[] { Entry("AssignedSalesperson"), Entry("SalespersonManager", kind: "Cc"), Entry("SelectedAddress", Left, "Bcc"), Entry("DocumentOwner") },
            salespersonCode: 7, ownerEmail: Left));
        Assert.Empty(Eligible(lines));
        Assert.All(lines, l => Assert.Contains("inactive", l.Reason));

        Assert.Empty(Eligible(await Resolve(Sample(new[] { Entry("SelectedUser", "leftuser") }, salespersonCode: 7))));
        Assert.Contains("never receive", await Refused(_admin.PostAsJsonAsync(Root + "/preview", Sample(new[] { Entry("Salesperson", "7") }))));
        Assert.Contains("never receive", await Refused(_admin.PostAsJsonAsync(Root + "/rules", new
        { name = "r", eventId = "sales.invoice.created", triggerType = "Event", priority = "Normal", recipients = new[] { Entry("Salesperson", "7") } })));
        Assert.Contains("inactive", await Refused(_admin.PutAsJsonAsync(Root + "/settings", Settings(administrators: Left))));
        Assert.Contains("inactive", await Refused(_admin.PutAsJsonAsync(Root + "/settings", Settings(testSend: true, tests: Left))));
        Assert.Contains("inactive", await Refused(_admin.PutAsJsonAsync(Root + "/managers", Managers((2, "X", Left, true)))));
        Assert.Contains("inactive", await Refused(_admin.PutAsJsonAsync(Root + "/user-emails", new { items = new[] { new { username = "boss", email = Left } } })));
        Assert.Contains("inactive", await Refused(_admin.PutAsJsonAsync(Root + "/managers", Managers((7, "X", Boss, true)))));
    }

    // ---- customers, suppliers, typed addresses ----------------------------------------------------

    [Fact]
    public async Task Customers_suppliers_and_typed_outsiders_are_refused_by_default_whatever_their_domain()
    {
        var lines = await Resolve(Sample(new[]
        {
            Entry("Customer"), Entry("SelectedAddress", GmailCustomer), Entry("SelectedAddress", "stranger@gmail.com"), Entry("SelectedAddress", "stranger@company-example.com"),
            Entry("DocumentOwner")
        }, customerEmail: CustomerAddress, ownerEmail: "someone@elsewhere.example"));
        Assert.Empty(Eligible(lines));
        Assert.Contains(lines, l => l.Address == CustomerAddress && l.Reason!.StartsWith("Customer:"));
        Assert.Contains(lines, l => l.Address == GmailCustomer && l.Reason!.StartsWith("Customer:"));
        Assert.Contains(lines, l => l.Address == "stranger@gmail.com" && l.Reason!.StartsWith("External"));
        Assert.Contains(lines, l => l.Address == "stranger@company-example.com" && l.Reason!.StartsWith("External")); // the company's own domain is no pass

        var supplier = await Resolve(Sample(new[] { Entry("Supplier"), Entry("SelectedAddress", Supplier, "Cc") }, eventId: "purchase.order.created", salespersonCode: null, supplierEmail: Supplier));
        Assert.All(supplier, l => Assert.StartsWith("Supplier:", l.Reason));

        // a typed address the company has recorded itself is internal
        Assert.Equal(new[] { One }, Eligible(await Resolve(Sample(new[] { Entry("SelectedAddress", One) }))));
    }

    [Fact]
    public async Task Opening_to_outsiders_needs_its_own_permission_and_confirmation_and_each_switch_is_separate()
    {
        var settingsOnly = _api.Client("SettingsOnly");
        foreach (var opened in new[] { Settings(customers: true), Settings(suppliers: true), Settings(typed: true), Settings(domains: "gmail.com") })
            await Refused(settingsOnly.PutAsJsonAsync(Root + "/settings", opened), HttpStatusCode.Forbidden);
        Assert.Contains("Confirm", await Refused(_admin.PutAsJsonAsync(Root + "/settings", Settings(customers: true, confirm: false))));
        Assert.Equal(0, _api.Db.Scalar<int>("SELECT COUNT(*) FROM dbo.NotificationSetting"));

        await Ok(_admin.PutAsJsonAsync(Root + "/settings", Settings(customers: true)));
        var lines = await Resolve(Sample(new[] { Entry("Customer"), Entry("SelectedAddress", Supplier), Entry("SelectedAddress", "stranger@gmail.com") }, customerEmail: CustomerAddress));
        Assert.Equal(new[] { CustomerAddress }, Eligible(lines)); // suppliers and typed outsiders stay off

        // closing again needs no extra permission
        await Ok(settingsOnly.PutAsJsonAsync(Root + "/settings", Settings()));
        Assert.Empty(Eligible(await Resolve(Sample(new[] { Entry("Customer") }, customerEmail: CustomerAddress))));
        Assert.Equal(0, _api.Db.Scalar<int>("SELECT CAST(EngineEnabled AS int) FROM dbo.NotificationSetting")); // nothing here can start production sending
    }

    [Fact]
    public async Task The_domain_list_narrows_but_never_authorises_by_itself()
    {
        await Ok(_admin.PutAsJsonAsync(Root + "/settings", Settings(domains: "gmail.com")));
        var typed = new[] { Entry("SelectedAddress", "stranger@gmail.com"), Entry("SelectedAddress", "stranger@partner.example"), Entry("SelectedAddress", GmailCustomer) };
        Assert.Empty(Eligible(await Resolve(Sample(typed)))); // listed domain, but typed outsiders are off

        await Ok(_admin.PutAsJsonAsync(Root + "/settings", Settings(typed: true, domains: "gmail.com")));
        var lines = await Resolve(Sample(typed));
        Assert.Equal(new[] { "stranger@gmail.com" }, Eligible(lines));
        Assert.Contains(lines, l => l.Address == "stranger@partner.example" && l.Reason!.Contains("approved list"));
        Assert.Contains(lines, l => l.Address == GmailCustomer && l.Reason!.StartsWith("Customer:")); // still a customer

        Assert.Contains("Approved domains", await Refused(_admin.PutAsJsonAsync(Root + "/settings", Settings(domains: "not a domain"))));
        Assert.Contains("customer", await Refused(_admin.PutAsJsonAsync(Root + "/settings", Settings(administrators: CustomerAddress))));
        Assert.Contains("supplier", await Refused(_admin.PutAsJsonAsync(Root + "/settings", Settings(testSend: true, tests: Supplier))));
    }

    // ---- preview, visibility and logs ---------------------------------------------------------------

    [Fact]
    public async Task Preview_shows_content_and_reasons_and_hides_addresses_from_those_who_may_not_see_them()
    {
        await AddBossFor2();
        var templateId = (await Ok(_admin.PostAsJsonAsync(Root + "/templates", new
        { name = "t", eventId = "sales.invoice.created", subject = "Invoice for {{CustomerName}}", bodyHtml = "<p>{{SalespersonName}}</p>" }))).GetProperty("id").GetInt32();
        var ruleId = (await Ok(_admin.PostAsJsonAsync(Root + "/rules", new
        {
            name = "r", eventId = "sales.invoice.created", triggerType = "Event", priority = "Normal", templateId,
            conditions = new { field = "TotalAmount", @operator = "GreaterThan", values = new[] { "100" } },
            recipients = new[] { Entry("AssignedSalesperson"), Entry("SalespersonManager") }
        }))).GetProperty("id").GetInt32();

        var full = await Ok(_admin.PostAsJsonAsync(Root + "/preview", new { ruleId, salespersonCode = 2, data = new Dictionary<string, string> { ["TotalAmount"] = "500", ["CustomerName"] = "Made Up Ltd" } }));
        Assert.True(full.GetProperty("conditionsMet").GetBoolean());
        Assert.Equal(2, full.GetProperty("eligibleCount").GetInt32());
        Assert.Equal("Invoice for Made Up Ltd", full.GetProperty("subject").GetString());
        Assert.Contains("Test Person One", full.GetProperty("html").GetString());

        var tester = _api.Client("Tester");
        var masked = await Ok(tester.PostAsJsonAsync(Root + "/preview", new { ruleId, salespersonCode = 2, data = new Dictionary<string, string> { ["TotalAmount"] = "50" } }));
        Assert.True(masked.GetProperty("addressesMasked").GetBoolean());
        Assert.False(masked.GetProperty("conditionsMet").GetBoolean());
        Assert.Equal(0, masked.GetProperty("eligibleCount").GetInt32());
        var raw = masked.GetRawText();
        Assert.Contains("o***@company-example.com", raw);
        Assert.DoesNotContain(One, raw);
        Assert.DoesNotContain(Boss, raw);

        var logs = (await Ok(_admin.GetAsync($"{Root}/logs?ruleId={ruleId}&stage=Resolve"))).EnumerateArray().Select(l => l.GetProperty("message").GetString()!).ToList();
        Assert.Contains(logs, m => m.StartsWith("Eligible: To AssignedSalesperson o***@"));
        Assert.DoesNotContain(logs, m => m.Contains(One) || m.Contains(Boss));
        await Resolve(Sample(new[] { Entry("SalespersonManager"), Entry("Customer") }, salespersonCode: 45, customerEmail: CustomerAddress));
        logs = (await Ok(_admin.GetAsync($"{Root}/logs?stage=Resolve"))).EnumerateArray().Select(l => l.GetProperty("level").GetString() + " " + l.GetProperty("message").GetString()).ToList();
        Assert.Contains(logs, m => m.StartsWith("Warning") && m.Contains("No manager is mapped"));
        Assert.Contains(logs, m => m.StartsWith("Warning") && m.Contains("switched off") && !m.Contains(CustomerAddress));
        Assert.Equal(0, _api.Db.Scalar<int>("SELECT COUNT(*) FROM dbo.NotificationQueue"));
        Assert.Empty(_api.Smtp.Recipients);
    }

    [Fact]
    public async Task Typed_addresses_do_not_leak_to_people_who_may_not_see_them()
    {
        const string typed = "private.person@company-example.com";
        var never = new { field = "TotalAmount", @operator = "GreaterThan", values = new[] { "1000000" } };
        var ruleId = (await Ok(_admin.PostAsJsonAsync(Root + "/rules", new
        { name = "typed", eventId = "sales.invoice.created", triggerType = "Event", priority = "Normal", recipients = new[] { Entry("SelectedAddress", typed, conditions: never), Entry("SelectedAddress", "other.person@company-example.com", "Cc") } }))).GetProperty("id").GetInt32();

        Assert.Contains(typed, (await Ok(_admin.GetAsync($"{Root}/rules/{ruleId}"))).GetRawText());
        Assert.Contains(typed, (await Ok(_api.Client("Mapper").GetAsync($"{Root}/rules/{ruleId}"))).GetRawText()); // writes rules
        foreach (var role in new[] { "Viewer", "Tester" })
        {
            var rule = (await Ok(_api.Client(role).GetAsync($"{Root}/rules/{ruleId}"))).GetRawText();
            Assert.DoesNotContain("private.person", rule);
            Assert.DoesNotContain("other.person", rule);
        }
        var preview = (await Ok(_api.Client("Tester").PostAsJsonAsync(Root + "/preview", new { ruleId }))).GetRawText();
        Assert.DoesNotContain("private.person", preview);
        Assert.DoesNotContain("other.person", preview);
        var list = (await Ok(_api.Client("Viewer").GetAsync(Root + "/rules"))).GetRawText();
        Assert.DoesNotContain("person@", list);
        Assert.DoesNotContain("private.person", (await Ok(_admin.GetAsync(Root + "/logs"))).GetRawText());
    }

    // ---- test send ----------------------------------------------------------------------------------

    [Fact]
    public async Task Test_send_is_off_by_default_and_only_ever_reaches_the_test_address()
    {
        await AddBossFor2();
        await Ok(_admin.PutAsJsonAsync("/api/admin/email-configuration", new { smtpHost = "127.0.0.1", smtpPort = _api.Smtp.Port, encryption = "None", useAuthentication = false, senderEmail = "portal@company-example.com" }));
        object Send(string to = Tester, bool confirm = true) => new
        {
            eventId = "sales.invoice.created", salespersonCode = 2, testRecipient = to, confirm,
            recipients = new[] { Entry("AssignedSalesperson"), Entry("SalespersonManager", kind: "Cc"), Entry("Customer", kind: "Bcc") }, customerEmail = CustomerAddress
        };

        Assert.Contains("switched off", await Refused(_admin.PostAsJsonAsync(Root + "/test-send", Send())));
        Assert.Contains("at least one test recipient", await Refused(_admin.PutAsJsonAsync(Root + "/settings", Settings(testSend: true))));
        Assert.Contains("Confirm", await Refused(_admin.PutAsJsonAsync(Root + "/settings", Settings(testSend: true, tests: Tester, confirm: false))));
        await Ok(_admin.PutAsJsonAsync(Root + "/settings", Settings(testSend: true, tests: Tester)));

        Assert.Contains("Confirm", await Refused(_admin.PostAsJsonAsync(Root + "/test-send", Send(confirm: false))));
        foreach (var other in new[] { One, Boss, CustomerAddress, "stranger@gmail.com", "a@b.com; qa@company-example.com", "" })
            await Refused(_admin.PostAsJsonAsync(Root + "/test-send", Send(other)));
        Assert.Empty(_api.Smtp.Recipients);

        var sent = await Ok(_admin.PostAsJsonAsync(Root + "/test-send", Send()));
        Assert.True(sent.GetProperty("success").GetBoolean(), sent.GetProperty("message").GetString());
        Assert.Equal("RCPT TO:<" + Tester, Assert.Single(_api.Smtp.Recipients).TrimEnd('>'));
        var message = _api.Smtp.Messages.Single();
        Assert.Contains("Subject: [TEST]", message);
        Assert.Contains("TEST MESSAGE", message);
        foreach (var real in new[] { One, Boss, CustomerAddress }) Assert.DoesNotContain(real, message);

        var logs = (await Ok(_admin.GetAsync(Root + "/logs?stage=TestSend"))).EnumerateArray().Select(l => l.GetProperty("message").GetString()!).ToList();
        Assert.Contains(logs, m => m.StartsWith("Sent: test to q***@"));
        Assert.Contains(logs, m => m.StartsWith("Refused:") && m.Contains("not on the test recipient list"));
        Assert.DoesNotContain(logs, m => m.Contains(Tester));

        for (var i = 0; i < 4; i++) await Ok(_admin.PostAsJsonAsync(Root + "/test-send", Send()));
        Assert.Contains("Too many", await Refused(_admin.PostAsJsonAsync(Root + "/test-send", Send())));
        Assert.Equal(5, _api.Smtp.Recipients.Count);
        Assert.Equal(0, _api.Db.Scalar<int>("SELECT COUNT(*) FROM dbo.NotificationQueue"));
    }

    // ---- manager mapping ------------------------------------------------------------------------------

    [Fact]
    public async Task Managers_can_be_added_changed_and_deactivated_with_an_audit_trail()
    {
        await AddBossFor2();
        await Ok(_admin.PutAsJsonAsync(Root + "/managers", Managers((2, "New Boss", "newboss@company-example.com", true))));
        Assert.Equal(1, _api.Db.Scalar<int>("SELECT COUNT(*) FROM dbo.NotificationManager"));
        var rows = await Ok(_admin.PutAsJsonAsync(Root + "/managers", Managers((2, null, null, false))));
        var row = rows.EnumerateArray().Single(r => r.GetProperty("slpCode").GetInt32() == 2);
        Assert.False(row.GetProperty("mappingActive").GetBoolean());
        Assert.Equal("newboss@company-example.com", row.GetProperty("managerEmail").GetString()); // kept for history
        Assert.Contains("No manager is mapped", (await Resolve(Sample(new[] { Entry("SalespersonManager") }))).Single().Reason);

        var audit = (await Ok(_admin.GetAsync(Root + "/managers/audit?slpCode=2"))).EnumerateArray().Select(a => a.GetProperty("action").GetString()!).Reverse().ToArray();
        Assert.Equal(new[] { "Create", "Update", "Deactivate" }, audit);
    }

    [Fact]
    public async Task A_manager_import_with_any_invalid_row_saves_nothing_and_says_why()
    {
        var message = await Refused(_admin.PutAsJsonAsync(Root + "/managers", Managers((45, "Good", Boss, true), (2, "", "not-an-address", true), (999, "X", Boss, true), (7, "X", Boss, true))));
        foreach (var expected in new[] { "name", "valid manager email", "999", "inactive" }) Assert.Contains(expected, message);
        Assert.Contains("more than once", await Refused(_admin.PutAsJsonAsync(Root + "/managers", Managers((2, "A", Boss, true), (2, "B", Admin, true)))));
        Assert.Contains("own", await Refused(_admin.PutAsJsonAsync(Root + "/managers", Managers((2, "A", One, true)))));
        Assert.Contains("customer", await Refused(_admin.PutAsJsonAsync(Root + "/managers", Managers((2, "A", CustomerAddress, true)))));
        Assert.Contains("supplier", await Refused(_admin.PutAsJsonAsync(Root + "/managers", Managers((2, "A", Supplier, true)))));
        Assert.Contains("not an active portal user", await Refused(_admin.PutAsJsonAsync(Root + "/managers", new { items = new[] { new { slpCode = 2, managerName = "A", managerEmail = Boss, managerUsername = "gone", active = true } } })));
        Assert.Contains("no mapping", await Refused(_admin.PutAsJsonAsync(Root + "/managers", Managers((45, null, null, false)))));
        Assert.Equal(0, _api.Db.Scalar<int>("SELECT COUNT(*) FROM dbo.NotificationManager"));
        Assert.Contains("not a portal user", await Refused(_admin.PutAsJsonAsync(Root + "/user-emails", new { items = new[] { new { username = "ghost", email = Boss } } })));
    }

    // ---- security -------------------------------------------------------------------------------------

    [Fact]
    public async Task Every_new_endpoint_needs_its_permission()
    {
        (string Method, string Path, object? Body, string[] Allowed)[] all =
        {
            ("GET", "/settings", null, new[] { "SettingsOnly" }), ("PUT", "/settings", Settings(), new[] { "SettingsOnly" }),
            ("GET", "/managers", null, new[] { "SettingsOnly" }), ("PUT", "/managers", Managers((2, "A", Boss, true)), new[] { "SettingsOnly" }),
            ("GET", "/managers/audit", null, new[] { "SettingsOnly" }), ("GET", "/user-emails", null, new[] { "SettingsOnly" }),
            ("PUT", "/user-emails", new { items = new[] { new { username = "boss", email = Boss } } }, new[] { "SettingsOnly" }),
            ("GET", "/sample-options", null, new[] { "Tester" }), ("POST", "/preview", Sample(new[] { Entry("AssignedSalesperson") }), new[] { "Tester" }),
            ("POST", "/test-send", new { eventId = "sales.invoice.created", testRecipient = Tester, confirm = true }, new[] { "Tester" }),
            ("GET", "/logs", null, new[] { "UserDesk" })
        };
        foreach (var (method, path, body, allowed) in all)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await SecurityApi.Send(_api.Client(null), method, Root + path, body)).StatusCode);
            foreach (var role in new[] { "Nobody", "Sales", "Viewer", "Mapper", "Tester", "SettingsOnly", "UserDesk" }.Except(allowed))
            {
                var status = (await SecurityApi.Send(_api.Client(role), method, Root + path, body)).StatusCode;
                Assert.True(status == HttpStatusCode.Forbidden, $"{role} {method} {path} -> {(int)status}");
            }
            var own = (await SecurityApi.Send(_api.Client(allowed[0]), method, Root + path, body)).StatusCode;
            Assert.True(own is not (HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized), $"{allowed[0]} {method} {path} -> {(int)own}");
        }
    }

    [Fact]
    public async Task No_smtp_password_appears_in_logs_audit_or_answers()
    {
        const string secret = "Very-Secret-App-Password-77";
        await Ok(_admin.PutAsJsonAsync("/api/admin/email-configuration", new { smtpHost = "smtp.company-example.com", smtpPort = 587, encryption = "StartTls", useAuthentication = true, username = "portal@company-example.com", senderEmail = "portal@company-example.com" }));
        await Ok(_admin.PutAsJsonAsync("/api/admin/email-configuration/password", new { password = secret }));
        await Ok(_admin.PutAsJsonAsync(Root + "/settings", Settings(testSend: true, tests: Tester)));
        var settings = await Ok(_admin.GetAsync(Root + "/settings"));
        Assert.True(settings.GetProperty("smtpPasswordSet").GetBoolean());
        Assert.False(settings.GetProperty("productionSendingAvailable").GetBoolean());
        Assert.DoesNotContain(secret, settings.GetRawText());
        await Resolve(Sample(new[] { Entry("AssignedSalesperson") }));
        Assert.Equal(0, _api.Db.Scalar<int>($"SELECT COUNT(*) FROM dbo.NotificationAudit WHERE Detail LIKE '%{secret}%'"));
        Assert.Equal(0, _api.Db.Scalar<int>($"SELECT COUNT(*) FROM dbo.NotificationLog WHERE Message LIKE '%{secret}%'"));
    }
}

public class MaskingTests
{
    [Theory]
    [InlineData("name@company-example.com", "n***@company-example.com")]
    [InlineData("a@b.com; qa@company-example.com", "***")]
    [InlineData("a@b.com,qa@company-example.com", "***")]
    [InlineData("Some One <qa@company-example.com>", "***")]
    [InlineData("qa@company-example.com\nBcc: x@y.com", "***")]
    [InlineData("not an address", "***")]
    [InlineData("", "")]
    public void Only_a_single_valid_address_keeps_any_part(string input, string expected) =>
        Assert.Equal(expected, SAPB1.Api.Services.Notifications.RecipientResolver.Mask(input));
}

/// <summary>db/012 and its rollback on temporary tables.</summary>
// schema scripts in tempdb can deadlock when two classes run them at once
[Collection("api")]
public sealed class NotificationRecipientMigrationTests : IDisposable
{
    private readonly TempNotificationSchema _db = new();
    public void Dispose() => _db.Dispose();

    private int Column(string table, string column) => _db.Scalar<int>($"SELECT ISNULL(COL_LENGTH('dbo.{table}', '{column}'), 0)");

    [Fact]
    public void Adds_its_switches_off_runs_twice_and_rolls_back()
    {
        _db.RunScript("011_Notifications.sql");
        _db.Execute("INSERT INTO dbo.NotificationSetting (CompanyCode, UpdatedBy) VALUES ('AOPL', 'before')");
        _db.RunScript("012_NotificationRecipients.sql");
        _db.RunScript("012_NotificationRecipients.sql");
        foreach (var column in new[] { "AllowTypedExternal", "AllowTestSend", "TestRecipients", "AdministratorEmails" }) Assert.NotEqual(0, Column("NotificationSetting", column));
        Assert.NotEqual(0, Column("NotificationManager", "IsActive"));
        Assert.Equal(0, _db.Scalar<int>("SELECT CAST(AllowTypedExternal AS int) + CAST(AllowTestSend AS int) + CAST(AllowCustomerEmails AS int) + CAST(AllowSupplierEmails AS int) FROM dbo.NotificationSetting"));

        _db.RunScript("012_NotificationRecipients_rollback.sql");
        _db.RunScript("012_NotificationRecipients_rollback.sql");
        Assert.Equal(0, Column("NotificationSetting", "AllowTestSend"));
        Assert.Equal(0, Column("NotificationManager", "IsActive"));
        Assert.NotEqual(0, Column("NotificationSetting", "AllowCustomerEmails")); // from 011, untouched
        Assert.Equal("before", _db.Scalar<string>("SELECT UpdatedBy FROM dbo.NotificationSetting"));
    }
}
