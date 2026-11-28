using Dapper;
using Microsoft.Data.SqlClient;
using SAPB1.Api.Auth;
using SAPB1.Api.Services.Notifications;
using Xunit;

namespace SAPB1.Api.Tests;

public class EventCatalogTests
{
    [Fact]
    public void Every_requested_event_is_listed_once_and_none_claims_to_work_yet()
    {
        Assert.Equal(EventCatalog.All.Count, EventCatalog.All.Select(e => e.Id).Distinct().Count());
        Assert.Equal(17, EventCatalog.All.Count(e => e.Category == "Sales"));
        Assert.Equal(10, EventCatalog.All.Count(e => e.Category == "Payments"));
        Assert.Equal(8, EventCatalog.All.Count(e => e.Category == "Inventory"));
        Assert.Equal(8, EventCatalog.All.Count(e => e.Category == "Purchasing"));
        Assert.Equal(7, EventCatalog.All.Count(e => e.Category == "Management"));
        Assert.DoesNotContain(EventCatalog.All, e => e.Status == EventStatus.Implemented);
        Assert.All(EventCatalog.All.Where(e => e.Id.Contains(".credit.")), e => Assert.Equal(EventStatus.Unsupported, e.Status));
        Assert.All(EventCatalog.All, e => Assert.NotEmpty(e.Fields));
        Assert.All(EventCatalog.All, e => Assert.Equal(e.Fields.Count, e.Fields.Select(f => f.Name).Distinct().Count()));
        Assert.Null(EventCatalog.Find("sales.order.created'; DROP TABLE x"));
    }
}

public class ConditionTests
{
    private static readonly NotificationEvent Invoice = EventCatalog.Find("sales.invoice.created")!;
    private static readonly DateOnly Today = new(2026, 11, 28);

    private static readonly Dictionary<string, object?> Data = new()
    {
        ["TotalAmount"] = 150000.50m, ["CustomerName"] = "Northwind Traders", ["SalespersonCode"] = 45, ["DueDate"] = new DateOnly(2026, 12, 3),
        ["DocumentDate"] = new DateTime(2026, 11, 18, 9, 30, 0), ["BranchName"] = "", ["CustomerGroup"] = null
    };

    private static ConditionNode Test(string field, string op, params string[] values) => new() { Field = field, Operator = op, Values = values.ToList() };
    private static ConditionNode Group(string logic, params ConditionNode[] items) => new() { Logic = logic, Items = items.ToList() };
    private static bool Eval(ConditionNode? n) => Conditions.Evaluate(n, Invoice, Data, Today);

    [Theory]
    [InlineData("TotalAmount", "GreaterThan", "150000", null, true)]
    [InlineData("TotalAmount", "GreaterOrEqual", "150000.50", null, true)]
    [InlineData("TotalAmount", "LessThan", "150000", null, false)]
    [InlineData("TotalAmount", "LessOrEqual", "150000.50", null, true)]
    [InlineData("TotalAmount", "Between", "200000", "100000", true)]
    [InlineData("TotalAmount", "Equals", "150000.5", null, true)]
    [InlineData("TotalAmount", "NotEquals", "1", null, true)]
    [InlineData("SalespersonCode", "In", "2", "45", true)]
    [InlineData("SalespersonCode", "NotIn", "2", "45", false)]
    [InlineData("CustomerName", "Equals", "NORTHWIND TRADERS", null, true)]
    [InlineData("CustomerName", "NotEquals", "northwind traders", null, false)]
    [InlineData("CustomerName", "Contains", "wind", null, true)]
    [InlineData("CustomerName", "NotContains", "pharma", null, true)]
    [InlineData("CustomerName", "StartsWith", "north", null, true)]
    [InlineData("CustomerName", "EndsWith", "ders", null, true)]
    [InlineData("DueDate", "DateAfter", "2026-12-01", null, true)]
    [InlineData("DueDate", "DateBefore", "2026-12-01", null, false)]
    [InlineData("DueDate", "DateEquals", "2026-12-03", null, true)]
    [InlineData("DueDate", "DaysBefore", "5", null, true)]
    [InlineData("DueDate", "DaysBefore", "4", null, false)]
    [InlineData("DocumentDate", "DaysAfter", "10", null, true)]
    [InlineData("DueDate", "Between", "2026-12-01", "2026-12-31", true)]
    public void Operators_work(string field, string op, string first, string? second, bool expected)
    {
        var node = second is null ? Test(field, op, first) : Test(field, op, first, second);
        Assert.Empty(Conditions.Validate(node, Invoice));
        Assert.Equal(expected, Eval(node));
    }

    [Fact]
    public void A_missing_value_never_satisfies_a_comparison_not_even_a_negative_one()
    {
        foreach (var field in new[] { "BranchName", "CustomerGroup", "Territory" })
        {
            Assert.True(Eval(Test(field, "IsEmpty")));
            Assert.False(Eval(Test(field, "IsNotEmpty")));
            foreach (var op in new[] { "Equals", "NotEquals", "Contains", "NotContains", "NotIn" }) Assert.False(Eval(Test(field, op, "x")));
        }
    }

    [Fact]
    public void And_or_and_nested_groups()
    {
        var big = Test("TotalAmount", "GreaterThan", "100000");
        var small = Test("TotalAmount", "LessThan", "10");
        var named = Test("CustomerName", "Contains", "wind");
        Assert.True(Eval(null));
        Assert.False(Eval(Group("And", big, small)));
        Assert.True(Eval(Group("Or", big, small)));
        var nested = Group("And", named, Group("Or", small, Group("And", big, named)));
        Assert.Empty(Conditions.Validate(nested, Invoice));
        Assert.True(Eval(nested));
        Assert.Equal("Customer contains wind AND (Total amount less than 10 OR (Total amount greater than 100000 AND Customer contains wind))", Conditions.Describe(nested, Invoice));
    }

    [Theory]
    [InlineData("OCRD.Password", "Equals", "x")]                    // not a catalogued field
    [InlineData("TotalAmount; DROP TABLE OINV", "Equals", "1")]
    [InlineData("TotalAmount", "Exec", "1")]
    [InlineData("TotalAmount", "Contains", "1")]                    // operator not valid for a number
    [InlineData("TotalAmount", "GreaterThan", "1 OR 1=1")]
    [InlineData("DueDate", "DateAfter", "01/12/2026")]
    [InlineData("DueDate", "DaysBefore", "-3")]
    [InlineData("CustomerName", "Equals", "")]
    public void Unapproved_input_is_rejected(string field, string op, string value) =>
        Assert.NotEmpty(Conditions.Validate(Test(field, op, value), Invoice));

    [Fact]
    public void Limits_and_malformed_trees_are_rejected()
    {
        var test = Test("TotalAmount", "GreaterThan", "1");
        Assert.NotEmpty(Conditions.Validate(Group("Xor", test), Invoice));
        Assert.NotEmpty(Conditions.Validate(Group("And"), Invoice));
        Assert.NotEmpty(Conditions.Validate(Group("And", Group("And", Group("And", Group("And", test)))), Invoice));
        Assert.NotEmpty(Conditions.Validate(Group("And", Enumerable.Repeat(test, 51).ToArray()), Invoice));
        Assert.NotEmpty(Conditions.Validate(Test("TotalAmount", "Between", "1"), Invoice));
        Assert.NotEmpty(Conditions.Validate(Test("CustomerName", "In", Enumerable.Repeat("a", 101).ToArray()), Invoice));
        Assert.NotEmpty(Conditions.Validate(Test("CustomerName", "Equals", new string('a', 201)), Invoice));
        Assert.NotEmpty(Conditions.Validate(new ConditionNode { Logic = "And", Items = new() { null! } }, Invoice));
        Assert.False(Conditions.Evaluate(new ConditionNode { Logic = "Xor", Items = new() { test } }, Invoice, Data, Today));
    }
}

public class TemplateTests
{
    private static readonly NotificationEvent Invoice = EventCatalog.Find("sales.invoice.created")!;

    private static Dictionary<string, object?> Data(string customer) => new()
    {
        ["CustomerName"] = customer, ["DocumentNumber"] = "INV-1", ["TotalAmount"] = 12345678.5m, ["DueDate"] = new DateOnly(2026, 12, 3),
        ["PortalLink"] = "https://portal.example.com/sales"
    };

    [Fact]
    public void Values_are_substituted_formatted_and_encoded()
    {
        var m = Templates.Render("Invoice {{DocumentNumber}} for {{CustomerName}}",
            "<p>{{CustomerName}} owes <b>{{TotalAmount}}</b> by {{DueDate}}.</p><p><a href=\"{{PortalLink}}\">Open</a></p>{{ItemsTable}}",
            null, Invoice, Data("A & <B>"), new[] { new ItemLine("IT1", "<script>x</script>", 2, 100) });
        Assert.Equal("Invoice INV-1 for A & <B>", m.Subject);
        Assert.Contains("A &amp; &lt;B&gt; owes", m.Html);
        Assert.Contains("1,23,45,678.5", m.Html);
        Assert.Contains("03 Dec 2026", m.Html);
        Assert.Contains("href=\"https://portal.example.com/sales\"", m.Html);
        Assert.DoesNotContain("<script", m.Html);
        Assert.Contains("owes", m.Text);
        Assert.DoesNotContain("<p>", m.Text);
    }

    [Theory]
    [InlineData("<script>alert(1)</script><p>ok</p>", "<script")]
    [InlineData("<p onclick=\"steal()\">ok</p>", "onclick")]
    [InlineData("<a href=\"javascript:alert(1)\">ok</a>", "javascript:")]
    [InlineData("<img src=\"https://tracker.example/x.png\"><p>ok</p>", "<img")]
    [InlineData("<form action=\"https://evil.example\"><input name=\"password\"></form>ok", "<form")]
    [InlineData("<iframe src=\"https://evil.example\"></iframe>ok", "<iframe")]
    [InlineData("<p style=\"background:url(https://evil.example/x)\">ok</p>", "url(")]
    public void Dangerous_markup_is_removed(string html, string mustNotRemain)
    {
        var m = Templates.Render("s", html, null, Invoice, Data("x"));
        Assert.DoesNotContain(mustNotRemain, m.Html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ok", m.Html);
    }

    [Fact]
    public void Data_cannot_add_mail_headers_or_new_variables()
    {
        var m = Templates.Render("{{CustomerName}}", "<p>{{CustomerName}}</p>", null, Invoice, Data("x\r\nBcc: someone@example.com {{PortalLink}}"));
        Assert.DoesNotContain("\n", m.Subject);
        Assert.DoesNotContain("\r", m.Subject);
        Assert.Contains("{{PortalLink}}", m.Subject); // inserted data is not expanded again
    }

    [Theory]
    [InlineData("{{Password}}")]
    [InlineData("{{SupplierName}}")] // belongs to purchasing events
    [InlineData("{{ CustomerName }}")]
    [InlineData("{{CustomerName.GetType()}}")]
    [InlineData("{{7*7}}")]
    [InlineData("{{CustomerName")]
    public void Unknown_or_malformed_variables_are_refused(string body)
    {
        Assert.NotEmpty(Templates.Validate("s", body, null, Invoice));
        Assert.Throws<ArgumentException>(() => Templates.Render("s", body, null, Invoice, Data("x")));
    }

    [Fact]
    public void The_subject_must_be_one_line() => Assert.NotEmpty(Templates.Validate("a\r\nBcc: b@example.com", "x", null, Invoice));
}

public class ScheduleAndKeyTests
{
    private const string India = "India Standard Time";
    private static DateTime Utc(int m, int d, int h, int min = 0) => new(2026, m, d, h, min, 0, DateTimeKind.Utc);
    private static Schedule Make(string frequency, string? time = "09:00", DayOfWeek[]? days = null, int? dayOfMonth = null, int? every = null, DateOnly? start = null, DateOnly? end = null) =>
        new(frequency, time is null ? null : TimeOnly.Parse(time), days, dayOfMonth, every, India, start ?? new DateOnly(2026, 11, 1), end);

    [Fact]
    public void Daily_uses_local_time()
    {
        var s = Make("Daily");
        Assert.Equal(Utc(11, 28, 3, 30), ScheduleCalculator.NextUtc(s, Utc(11, 28, 3, 0)));    // 08:30 IST -> today 09:00 IST
        Assert.Equal(Utc(11, 29, 3, 30), ScheduleCalculator.NextUtc(s, Utc(11, 28, 3, 30)));   // exactly at the run -> tomorrow
    }

    [Fact]
    public void Business_days_weekly_monthly_and_interval()
    {
        var weekdays = new[] { DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday };
        Assert.Equal(Utc(11, 30, 3, 30), ScheduleCalculator.NextUtc(Make("Daily", days: weekdays), Utc(11, 28, 5))); // Saturday -> Monday
        Assert.Equal(Utc(12, 2, 3, 30), ScheduleCalculator.NextUtc(Make("Weekly", days: new[] { DayOfWeek.Wednesday }), Utc(11, 28, 5)));
        Assert.Equal(Utc(11, 30, 3, 30), ScheduleCalculator.NextUtc(Make("Monthly", dayOfMonth: 31), Utc(11, 28, 5)));  // November has 30
        Assert.Equal(Utc(11, 28, 5, 0), ScheduleCalculator.NextUtc(Make("Interval", "00:00", every: 45, start: new DateOnly(2026, 11, 28)), Utc(11, 28, 4, 30)));
    }

    [Fact]
    public void Start_and_end_dates_are_respected()
    {
        Assert.Equal(Utc(12, 10, 3, 30), ScheduleCalculator.NextUtc(Make("Daily", start: new DateOnly(2026, 12, 10)), Utc(11, 28, 5)));
        Assert.Null(ScheduleCalculator.NextUtc(Make("Daily", end: new DateOnly(2026, 11, 28)), Utc(11, 28, 5)));
    }

    [Fact]
    public void Invalid_schedules_are_refused()
    {
        Assert.NotEmpty(ScheduleCalculator.Validate(Make("Weekly")));
        Assert.NotEmpty(ScheduleCalculator.Validate(Make("Monthly")));
        Assert.NotEmpty(ScheduleCalculator.Validate(Make("Interval", every: 1)));
        Assert.NotEmpty(ScheduleCalculator.Validate(Make("Daily") with { TimeZoneId = "Nowhere" }));
        Assert.Null(ScheduleCalculator.NextUtc(Make("Hourly"), Utc(11, 28, 5)));
    }

    [Fact]
    public void The_same_message_gets_the_same_key_and_anything_different_gets_another()
    {
        var a = IdempotencyKey.ForEvent("AOPL", 1, "sales.invoice.created", "OINV:10", "created");
        Assert.Equal(a, IdempotencyKey.ForEvent("AOPL", 1, "sales.invoice.created", "OINV:10 ", "created"));
        Assert.Equal(64, a.Length);
        var others = new[]
        {
            IdempotencyKey.ForEvent("OTHER", 1, "sales.invoice.created", "OINV:10", "created"),
            IdempotencyKey.ForEvent("AOPL", 2, "sales.invoice.created", "OINV:10", "created"),
            IdempotencyKey.ForEvent("AOPL", 1, "sales.invoice.created", "OINV:11", "created"),
            IdempotencyKey.ForEvent("AOPL", 1, "sales.invoice.created", "OINV:10", "updated"),
            IdempotencyKey.ForEvent("AOPL", 1, "sales.invoice.created", "OINV:1", "0created"),
            IdempotencyKey.ForEvent("AOPL", 1, "sales.invoice.created", "OINV:10", "created", 2),
            IdempotencyKey.ForSchedule("AOPL", 1, Utc(11, 28, 3, 30), ""),
            IdempotencyKey.ForSchedule("AOPL", 1, Utc(11, 28, 3, 30), "", 2),
            IdempotencyKey.ForSchedule("AOPL", 1, Utc(11, 29, 3, 30), ""),
            IdempotencyKey.ForSchedule("AOPL", 1, Utc(11, 28, 3, 30), "OINV:10"),
            IdempotencyKey.ForSchedule("AOPL", 1, Utc(11, 28, 3, 30), "OINV:11")
        };
        Assert.Equal(others.Length + 1, others.Append(a).Distinct().Count());
    }

    [Fact]
    public void A_recipient_set_ignores_order_and_case_but_not_who_or_how()
    {
        var set = IdempotencyKey.RecipientSet(new[] { ("To", "a@company-example.com"), ("Cc", "b@company-example.com") });
        Assert.Equal(set, IdempotencyKey.RecipientSet(new[] { ("Cc", "B@Company-Example.com "), ("To", "a@company-example.com") }));
        Assert.NotEqual(set, IdempotencyKey.RecipientSet(new[] { ("To", "a@company-example.com"), ("Bcc", "b@company-example.com") }));
        Assert.NotEqual(set, IdempotencyKey.RecipientSet(new[] { ("To", "a@company-example.com") }));
    }
}

/// <summary>db/011 and its rollback, run against temporary tables in tempdb (needs PORTAL_TEST_SQL).</summary>
public sealed class NotificationMigrationTests : IDisposable
{
    private static readonly string[] Tables =
    {
        "NotificationSetting", "NotificationTemplate", "NotificationRuleRecipient", "NotificationScheduleRun", "NotificationSchedule",
        "NotificationRule", "NotificationEventPosition", "NotificationQueue", "NotificationLog", "NotificationAudit", "NotificationManager",
        "Permissions", "RolePermissions", "Roles"
    };

    private readonly string _prefix = $"##nt{Guid.NewGuid():N}"[..12] + "_";
    private readonly SqlConnection _db;

    public NotificationMigrationTests()
    {
        var raw = Environment.GetEnvironmentVariable("PORTAL_TEST_SQL") ?? throw new InvalidOperationException("Set PORTAL_TEST_SQL to run the database tests.");
        _db = new SqlConnection(new SqlConnectionStringBuilder(raw) { InitialCatalog = "tempdb", Pooling = false }.ConnectionString);
        _db.Open();
        Run($@"CREATE TABLE dbo.Permissions (Id INT IDENTITY PRIMARY KEY, Module NVARCHAR(50), Action NVARCHAR(50), PermissionKey NVARCHAR(101) UNIQUE, Description NVARCHAR(255));
               CREATE TABLE dbo.Roles (Id INT IDENTITY PRIMARY KEY, Name NVARCHAR(100));
               CREATE TABLE dbo.RolePermissions (RoleId INT, PermissionId INT);
               INSERT INTO dbo.Roles (Name) VALUES ('Administrator'), ('Manager'), ('Sales');");
    }

    private string Rewrite(string sql)
    {
        sql = sql.Replace("USE [SAPB1PortalAdmin];", "");
        foreach (var t in Tables) sql = System.Text.RegularExpressions.Regex.Replace(sql, $@"dbo\.{t}\b", _prefix + t);
        return System.Text.RegularExpressions.Regex.Replace(sql, $@"OBJECT_ID\('({System.Text.RegularExpressions.Regex.Escape(_prefix)}\w+)'", "OBJECT_ID('tempdb..$1'");
    }

    private static string Script(string name, [System.Runtime.CompilerServices.CallerFilePath] string here = "") =>
        File.ReadAllText(Path.Combine(Path.GetDirectoryName(here)!, "..", "SAPB1.Api", "db", name));

    private void Run(string sql) => _db.Execute(Rewrite(sql));
    private T One<T>(string sql) => _db.ExecuteScalar<T>(Rewrite(sql))!;
    private int TableCount() => Tables.Take(11).Count(t => One<int>($"SELECT ISNULL(OBJECT_ID('tempdb..{_prefix}{t}'), 0)") != 0);

    [Fact]
    public void Creates_everything_once_with_safe_defaults_and_removes_it_again()
    {
        Run(Script("011_Notifications.sql"));
        Run(Script("011_Notifications.sql")); // safe to run twice
        Assert.Equal(11, TableCount());
        Assert.Equal(12, One<int>("SELECT COUNT(*) FROM dbo.Permissions WHERE Module = 'Notification'"));
        Assert.Equal(12, One<int>("SELECT COUNT(*) FROM dbo.RolePermissions rp JOIN dbo.Roles r ON r.Id = rp.RoleId WHERE r.Name = 'Administrator'"));
        Assert.Equal(0, One<int>("SELECT COUNT(*) FROM dbo.RolePermissions rp JOIN dbo.Roles r ON r.Id = rp.RoleId WHERE r.Name <> 'Administrator'"));

        Run("INSERT INTO dbo.NotificationSetting (CompanyCode, UpdatedBy) VALUES ('AOPL', 't')");
        Assert.Equal(0, One<int>("SELECT CAST(EngineEnabled AS int) + CAST(AllowCustomerEmails AS int) + CAST(AllowSupplierEmails AS int) FROM dbo.NotificationSetting"));

        var insert = $"INSERT INTO dbo.NotificationQueue (CompanyCode, EventId, EventReference, ToAddresses, Subject, BodyHtml, IdempotencyKey) VALUES ('AOPL','e','r','a@b.c','s','h','{new string('A', 64)}')";
        Run(insert);
        var duplicate = Assert.Throws<SqlException>(() => Run(insert));
        Assert.Contains("duplicate", duplicate.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Throws<SqlException>(() => Run("UPDATE dbo.NotificationQueue SET Status = 'Whatever'"));

        Run(Script("011_Notifications_rollback.sql"));
        Run(Script("011_Notifications_rollback.sql"));
        Assert.Equal(0, TableCount());
        Assert.Equal(0, One<int>("SELECT COUNT(*) FROM dbo.Permissions"));
        Assert.Equal(3, One<int>("SELECT COUNT(*) FROM dbo.Roles"));
    }

    public void Dispose() => _db.Dispose();
}

public class NotificationPermissionTests
{
    [Fact]
    public void Notification_rights_are_administration_rights_that_restricted_roles_cannot_hold() =>
        Assert.True(AdminPolicy.IsAdminPermission("Notification.Activate"));
}
