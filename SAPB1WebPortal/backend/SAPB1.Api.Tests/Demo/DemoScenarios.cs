using System.Net;
using System.Net.Http.Json;
using static SAPB1.Api.Tests.Demo.DemoWorld;

namespace SAPB1.Api.Tests.Demo;

public sealed record DemoResult(string Id, string Title, bool Passed, List<string> Steps, string? Problem);

/// <summary>What one scenario says and checks. A failed expectation stops it and is reported, never hidden.</summary>
public sealed class DemoRun
{
    private readonly DemoWorld _w;
    public List<string> Steps { get; } = new();
    public DemoRun(DemoWorld world) => _w = world;

    public void Say(string step) => Steps.Add(step);

    public void Check(bool condition, string expectation)
    {
        if (!condition) throw new InvalidOperationException("Expected: " + expectation);
        Steps.Add("✓ " + expectation);
    }

    private static string Quote(string text) => text.Replace("'", "''");

    public int Count(string where) => _w.Api.Db.Scalar<int>($"SELECT COUNT(*) FROM dbo.NotificationQueue WHERE {where}");
    public int Queued(string key, string company = A) => Count($"RuleId = {_w.RuleId(key, company)}");
    public string Text(string column, string where) => _w.Api.Db.Scalar<string>($"SELECT TOP 1 CAST({column} AS NVARCHAR(MAX)) FROM dbo.NotificationQueue WHERE {where} ORDER BY Id DESC") ?? "";
    public string Latest(string key, string column, string company = A) => Text(column, $"RuleId = {_w.RuleId(key, company)}");
    public int Logs(string like) => _w.Api.Db.Scalar<int>($"SELECT COUNT(*) FROM dbo.NotificationLog WHERE Message LIKE '{Quote(like)}'");
}

/// <summary>
/// The demonstration scenarios, which are also the end-to-end validation: source, detection, rule, recipients, template, queue,
/// duplicates, expiry, the check before sending, delivery result, retry, history, permissions and company separation. All simulated.
/// </summary>
public static class DemoScenarios
{
    public sealed record Scenario(string Id, string Title, string Shows, Func<DemoWorld, DemoRun, Task> Run);

    private static string State(DemoWorld w, DemoRun r, string key) =>
        w.Api.Db.Scalar<string>($"SELECT Status FROM dbo.NotificationDetectorState WHERE RuleId = {w.RuleId(key)}");

    public static readonly IReadOnlyList<Scenario> All = new Scenario[]
    {
        new("order-created", "Sales order created", "A new order is detected, matched to the rule and queued for the salesperson and manager.", async (w, r) =>
        {
            var before = r.Queued("order-created");
            var order = w.Order();
            w.Order(total: 500, customer: "Small Order Shop (demo)");
            r.Say($"Entered order {order.DocNum} for 25,000 and a second one for only 500.");
            await w.DetectAsync();
            r.Check(r.Queued("order-created") == before + 1, "exactly one message: the 500 order does not meet the rule's minimum amount");
            r.Check(r.Latest("order-created", "ToAddresses") == Asha && r.Latest("order-created", "CcAddresses") == Manager, "To the salesperson, Cc the manager");
            await w.DeliverAsync();
            r.Check(r.Latest("order-created", "Status") == "Sent", "handed to the simulated mail server");
        }),

        new("order-cancelled", "Sales order cancelled", "A cancellation of an existing order is announced once.", async (w, r) =>
        {
            var order = w.Order(total: 15000);
            await w.DetectAsync();
            await w.DeliverAsync();
            var before = r.Queued("order-cancelled");
            w.Orders.Cancel(order.DocEntry, A);
            r.Say($"Order {order.DocNum} was cancelled.");
            await w.DetectAsync();
            r.Check(r.Queued("order-cancelled") == before + 1, "one cancellation message queued");
            await w.DetectAsync();
            r.Check(r.Queued("order-cancelled") == before + 1, "a second check does not repeat it");
            await w.DeliverAsync();
            r.Check(r.Latest("order-cancelled", "Status") == "Sent", "sent to the simulated mail server");
        }),

        new("invoice-created", "Invoice created", "A new A/R invoice is detected and queued.", async (w, r) =>
        {
            var before = r.Queued("invoice-created");
            var invoice = w.Invoice(salesperson: RaviCode, customer: "Contoso Retail (demo)");
            r.Say($"Entered invoice {invoice.DocNum}.");
            await w.DetectAsync();
            r.Check(r.Queued("invoice-created") == before + 1, "one invoice message queued");
            r.Check(r.Latest("invoice-created", "ToAddresses") == Ravi, "addressed to that invoice's salesperson");
            await w.DeliverAsync();
            r.Check(r.Latest("invoice-created", "Status") == "Sent", "sent to the simulated mail server");
        }),

        new("invoice-cancelled", "Invoice cancelled", "An invoice cancellation is announced.", async (w, r) =>
        {
            var invoice = w.Invoice(dueInDays: 25);
            await w.DetectAsync();
            await w.DeliverAsync();
            var before = r.Queued("invoice-cancelled");
            w.Invoices.Cancel(A, invoice.DocEntry);
            r.Say($"Invoice {invoice.DocNum} was cancelled.");
            await w.DetectAsync();
            r.Check(r.Queued("invoice-cancelled") == before + 1, "one cancellation message queued");
            await w.DeliverAsync();
            r.Check(r.Latest("invoice-cancelled", "Status") == "Sent", "sent to the simulated mail server");
        }),

        new("payment-received", "Payment received", "One payment covering two invoices produces one message listing both.", async (w, r) =>
        {
            var one = w.Invoice(total: 8000, dueInDays: 20);
            var two = w.Invoice(total: 6000, dueInDays: 20);
            await w.DetectAsync();
            var before = r.Queued("payment-received");
            var partialBefore = r.Queued("payment-partial");
            var payment = w.Payment(A, (one, 8000), (two, 6000));
            w.Invoices.Pay(A, one.DocEntry);
            w.Invoices.Pay(A, two.DocEntry);
            r.Say($"Payment {payment.DocNum} of 14,000 settles invoices {one.DocNum} and {two.DocNum}.");
            await w.DetectAsync();
            r.Check(r.Queued("payment-received") == before + 1, "one message for the payment, not one per invoice");
            var body = r.Latest("payment-received", "BodyHtml");
            r.Check(body.Contains(one.DocNum.ToString()) && body.Contains(two.DocNum.ToString()), "both invoices are listed");
            r.Check(r.Queued("payment-partial") == partialBefore, "not reported as a partial payment");
            await w.DetectAsync();
            r.Check(r.Queued("payment-received") == before + 1, "the same payment is not announced again");
            await w.DeliverAsync();
        }),

        new("payment-partial", "Partial payment", "A payment that leaves a balance is also reported as partial.", async (w, r) =>
        {
            var invoice = w.Invoice(total: 20000, dueInDays: 20);
            await w.DetectAsync();
            var before = r.Queued("payment-partial");
            var payment = w.Payment(A, (invoice, 5000));
            w.Invoices.Change(A, invoice.DocEntry, i => i.PaidToDate = 5000);
            r.Say($"Payment {payment.DocNum} pays 5,000 of invoice {invoice.DocNum} (20,000).");
            await w.DetectAsync();
            r.Check(r.Queued("payment-partial") == before + 1, "one partial-payment message");
            r.Check(r.Latest("payment-partial", "BodyHtml").Contains("15,000"), "it shows 15,000 still outstanding");
            await w.DeliverAsync();
        }),

        new("invoice-due", "Invoices due today and this week", "Scheduled reminders ahead of the due date.", async (w, r) =>
        {
            var today = w.Invoice(total: 7000, dueInDays: 0, customer: "Fabrikam Industries (demo)");
            var soon = w.Invoice(total: 9000, dueInDays: 4, customer: "Contoso Retail (demo)");
            r.Say($"Invoice {today.DocNum} is due today; {soon.DocNum} in 4 days.");
            var before = r.Queued("reminder-today");
            await w.RemindAsync("reminder-today");
            await w.RemindAsync("reminder-due");
            r.Check(r.Queued("reminder-today") == before + 1 && r.Latest("reminder-today", "BodyHtml").Contains(today.DocNum.ToString()), "a due-today summary lists today's invoice");
            r.Check(!r.Latest("reminder-today", "BodyHtml").Contains(soon.DocNum.ToString()), "the later invoice is not in it");
            r.Check(r.Latest("reminder-due", "BodyHtml").Contains(soon.DocNum.ToString()), "the due-this-week summary lists the later one");
            await w.DeliverAsync();
            r.Check(r.Latest("reminder-today", "Status") == "Sent", "sent to the simulated mail server");
        }),

        new("reminder-summary", "Overdue summary per salesperson", "Several overdue invoices become one summary per salesperson, with a total per currency.", async (w, r) =>
        {
            var one = w.Invoice(total: 10000, dueInDays: -12);
            var two = w.Invoice(total: 5000, dueInDays: -3, customer: "Contoso Retail (demo)", paid: 1000);
            var usd = w.Invoice(total: 300, dueInDays: -5, customer: "Fabrikam Industries (demo)", currency: "USD");
            var other = w.Invoice(salesperson: RaviCode, total: 2500, dueInDays: -8, customer: "Contoso Retail (demo)");
            var paid = w.Invoice(total: 4000, dueInDays: -9, paid: 4000);
            var cancelled = w.Invoice(total: 4000, dueInDays: -9);
            w.Invoices.Cancel(A, cancelled.DocEntry);
            r.Say("Entered overdue invoices for two salespeople in INR and USD, plus one already paid and one cancelled.");
            var before = r.Queued("reminder-overdue");
            await w.RemindAsync();
            r.Check(r.Queued("reminder-overdue") == before + 2, "one summary per salesperson, not one per invoice");
            var asha = r.Text("BodyHtml", $"RuleId = {w.RuleId("reminder-overdue")} AND ToAddresses = '{Asha}'");
            r.Check(new[] { one, two, usd }.All(i => asha.Contains(i.DocNum.ToString())), "Asha's summary lists all of Asha's overdue invoices");
            r.Check(!asha.Contains(other.DocNum.ToString()), "and none of Ravi's");
            r.Check(!asha.Contains(paid.DocNum.ToString()) && !asha.Contains(cancelled.DocNum.ToString()), "paid and cancelled invoices are left out");
            r.Check(asha.Contains("Total outstanding, INR") && asha.Contains("Total outstanding, USD"), "rupees and dollars are totalled separately, never added together");
            await w.RemindAsync();
            r.Check(r.Queued("reminder-overdue") == before + 2, "running again does not remind about the same invoices (7-day repeat interval)");
            await w.DeliverAsync();
        }),

        new("delivery-created", "Delivery created", "A delivery note raises a notification.", async (w, r) =>
        {
            var before = r.Queued("delivery-created");
            var delivery = w.Delivery(salesperson: RaviCode);
            r.Say($"Entered delivery {delivery.DocNum}.");
            await w.DetectAsync();
            r.Check(r.Queued("delivery-created") == before + 1, "one delivery message queued");
            await w.DeliverAsync();
        }),

        new("duplicate", "Duplicate protection", "The same document is never announced twice, even after a restart or an edit.", async (w, r) =>
        {
            var before = r.Queued("order-created");
            var order = w.Order(total: 40000);
            await w.DetectAsync();
            r.Check(r.Queued("order-created") == before + 1, "queued once");
            w.Orders.Change(order.DocEntry, A, o => o.DocTotal = 41000);
            r.Say("The order was edited and checked again twice.");
            await w.DetectAsync();
            await w.DetectAsync();
            r.Check(r.Queued("order-created") == before + 1, "still one message");
            await w.DeliverAsync();
        }),

        new("missing-salesperson", "No salesperson", "An order without a salesperson is not sent to anyone by guesswork.", async (w, r) =>
        {
            var before = r.Queued("order-created");
            var logged = r.Logs("%No eligible To recipient%");
            var order = w.Order(salesperson: -1);
            r.Say($"Order {order.DocNum} has no salesperson.");
            await w.DetectAsync();
            r.Check(r.Queued("order-created") == before, "nothing queued");
            r.Check(r.Logs("%No eligible To recipient%") > logged, "the reason is written to the delivery logs");
        }),

        new("inactive-salesperson", "Inactive salesperson", "An inactive salesperson never receives notifications.", async (w, r) =>
        {
            var before = r.Queued("order-created");
            var order = w.Order(salesperson: FormerCode);
            r.Say($"Order {order.DocNum} belongs to an inactive salesperson.");
            await w.DetectAsync();
            r.Check(r.Queued("order-created") == before, "nothing queued");
        }),

        new("disabled-rule", "Disabled rule", "A disabled rule does nothing, and does not send the backlog when re-enabled.", async (w, r) =>
        {
            var admin = w.Client();
            var url = $"{Root}/rules/{w.RuleId("order-created")}";
            async Task Switch(string action) =>
                await Ok(admin.PostAsJsonAsync($"{url}/{action}", new { version = (await Ok(admin.GetAsync(url))).GetProperty("version").GetInt64() }));
            await Switch("disable");
            var before = r.Queued("order-created");
            w.Order(total: 33000);
            r.Say("Disabled the rule and entered an order.");
            await w.DetectAsync();
            r.Check(r.Queued("order-created") == before, "nothing queued while disabled");
            await Switch("activate");
            await w.DetectAsync();
            r.Check(r.Queued("order-created") == before, "re-enabling starts from now: the order entered meanwhile is not sent");
        }),

        new("failure-recovery", "Detection failure and recovery", "If the source cannot be read nothing is lost; the next successful check catches up.", async (w, r) =>
        {
            await w.DetectAsync();
            var before = r.Queued("order-created");
            w.Order(total: 22000);
            w.Orders.Fail = new TimeoutException("simulated outage");
            try
            {
                r.Say("The sales order source stops answering.");
                await w.DetectAsync();
                r.Check(State(w, r, "order-created") == "Error", "the Detection screen shows an error");
                r.Check(r.Queued("order-created") == before, "nothing was queued and the position did not move");
            }
            finally { w.Orders.Fail = null; }
            r.Say("The source answers again.");
            await w.DetectAsync();
            r.Check(r.Queued("order-created") == before + 1 && State(w, r, "order-created") == "Ok", "the missed order is picked up and the state is healthy");
            await w.DeliverAsync();
        }),

        new("retry", "Temporary mail failure and retry", "A temporary refusal is retried; nothing is sent twice.", async (w, r) =>
        {
            var order = w.Order(total: 18000);
            await w.DetectAsync();
            var where = $"EventReference = 'ORDR:{order.DocEntry}' AND CompanyCode = '{A}'";
            w.Api.Smtp.RcptReply = "451 4.3.0 try again later";
            try { await w.DeliverAsync(); }
            finally { w.Api.Smtp.RcptReply = null; }
            r.Check(r.Text("Status", where) == "RetryPending", "marked for retry, not lost and not marked sent");
            w.Api.Db.Execute($"UPDATE dbo.NotificationQueue SET ScheduledAtUtc = DATEADD(minute, -1, SYSUTCDATETIME()) WHERE {where}");
            r.Say("The retry time arrives.");
            await w.DeliverAsync();
            r.Check(r.Text("Status", where) == "Sent", "sent on the second attempt");
        }),

        new("expiry", "Queue expiry", "A message that waited too long is cancelled instead of sent late.", async (w, r) =>
        {
            var order = w.Order(total: 19000);
            await w.DetectAsync();
            var where = $"EventReference = 'ORDR:{order.DocEntry}' AND CompanyCode = '{A}'";
            w.Api.Db.Execute($"UPDATE dbo.NotificationQueue SET ExpiresAtUtc = DATEADD(minute, -1, SYSUTCDATETIME()) WHERE {where}");
            r.Say("The message waited past its expiry time.");
            await w.DeliverAsync();
            r.Check(r.Text("Status", where) == "Cancelled" && r.Text("CancelReason", where) == "Expired", "cancelled as expired, not sent");
        }),

        new("revalidation", "Check before sending", "If the business fact has changed since queueing, the message is not sent.", async (w, r) =>
        {
            var order = w.Order(total: 21000);
            await w.DetectAsync();
            var where = $"EventReference = 'ORDR:{order.DocEntry}' AND RuleId = {w.RuleId("order-created")}";
            w.Orders.Cancel(order.DocEntry, A);
            r.Say($"Order {order.DocNum} was cancelled after its 'created' message was queued.");
            await w.DeliverAsync();
            r.Check(r.Text("Status", where) == "Cancelled", "the 'created' message is not sent");

            var invoice = w.Invoice(salesperson: RaviCode, total: 3500, dueInDays: -2);
            await w.RemindAsync();
            var reminder = $"RuleId = {w.RuleId("reminder-overdue")} AND ToAddresses = '{Ravi}' AND Status = 'Pending'";
            r.Check(r.Count(reminder) >= 1, "an overdue reminder is queued");
            var id = r.Text("Id", reminder);
            w.Invoices.Pay(A, invoice.DocEntry);
            r.Say($"Invoice {invoice.DocNum} is paid before the reminder is sent.");
            await w.DeliverAsync();
            r.Check(r.Text("Status", "Id = " + id) == "Cancelled", "a reminder about a paid invoice is not sent");
        }),

        new("isolation", "Company separation", "Documents, rules and messages of one company are invisible to the other.", async (w, r) =>
        {
            await w.DetectAsync(A); // anything still waiting for Company A is taken first
            var inA = r.Count($"CompanyCode = '{A}'");
            var before = r.Queued("order-created", B);
            var order = w.Order(B, salesperson: RaviCode, customer: "Company B Customer (demo)");
            r.Say($"Order {order.DocNum} entered in Demo Company B.");
            await w.DetectAsync(B);
            await w.DetectAsync(A);
            r.Check(r.Queued("order-created", B) == before + 1, "queued for Company B");
            r.Check(r.Count($"CompanyCode = '{A}'") == inA, "nothing new for Company A");
            var id = r.Latest("order-created", "Id", B);
            var seen = await w.Client(company: A).GetAsync($"{Root}/queue/{id}");
            r.Check(seen.StatusCode == HttpStatusCode.NotFound, "Company A cannot open Company B's message");
            await w.DeliverAsync(B);
        }),

        new("permissions", "Permissions", "The server enforces who may see and change what.", async (w, r) =>
        {
            var viewer = w.Client("Viewer");
            r.Check((await viewer.GetAsync(Root + "/rules")).StatusCode == HttpStatusCode.OK, "a view-only login can list rules");
            var url = $"{Root}/rules/{w.RuleId("order-created")}";
            r.Check((await viewer.PostAsJsonAsync(url + "/disable", new { version = 1 })).StatusCode == HttpStatusCode.Forbidden, "but cannot disable one");
            r.Check((await viewer.GetAsync(Root + "/queue")).StatusCode == HttpStatusCode.Forbidden, "and cannot see the queue");
            r.Check((await w.Client("Sales").GetAsync(Root + "/queue")).StatusCode == HttpStatusCode.Forbidden, "a salesperson login cannot, even if granted by mistake");
        }),
    };

    public static async Task<DemoResult> RunAsync(DemoWorld world, string id)
    {
        var scenario = All.FirstOrDefault(s => s.Id == id) ?? throw new KeyNotFoundException("Unknown scenario.");
        var run = new DemoRun(world);
        try
        {
            await scenario.Run(world, run);
            return new DemoResult(scenario.Id, scenario.Title, true, run.Steps, null);
        }
        catch (Exception ex)
        {
            return new DemoResult(scenario.Id, scenario.Title, false, run.Steps, ex.Message);
        }
    }
}
