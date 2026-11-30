// SIMULATION ONLY. The real notification API and engine behind a loopback port, with made-up documents, temporary tables in tempdb
// and a mail server inside this process. No SAP connection exists; no email leaves this machine.
//
//   usage: SAPB1.DemoHost <folder with the built web app> [port]        needs DEMO_SQL: a SQL Server connection string
using System.Net;
using System.Text;
using System.Text.Json;
using SAPB1.Api.Tests.Demo;

var web = Path.GetFullPath(args.Length > 0 ? args[0] : throw new ArgumentException("Give the folder with the built web app."));
var port = args.Length > 1 ? int.Parse(args[1]) : 5099;
if (!File.Exists(Path.Combine(web, "index.html"))) throw new FileNotFoundException("The web app is not built: " + web);

var sql = Environment.GetEnvironmentVariable("DEMO_SQL") ?? throw new InvalidOperationException("Set DEMO_SQL. Only temporary tables in tempdb are used.");
Environment.SetEnvironmentVariable("PORTAL_TEST_SQL", sql);       // the temporary schema forces the tempdb database
Environment.SetEnvironmentVariable("DEMO_SQL", null);
Environment.SetEnvironmentVariable("Notifications__Detector__Enabled", "true"); // shown on the Detection screen; nothing runs by itself
// keep the console readable and the project folder untouched
Environment.SetEnvironmentVariable("Serilog__MinimumLevel__Default", "Warning");
Environment.SetEnvironmentVariable("Hosting__LogFilePath", Path.Combine(Path.GetTempPath(), "sapb1-demo-logs", "demo-.log"));

// the API project folder, for the test web host: found above this program
var root = new DirectoryInfo(AppContext.BaseDirectory);
while (root is not null && !Directory.Exists(Path.Combine(root.FullName, "SAPB1.Api", "db"))) root = root.Parent;
Environment.SetEnvironmentVariable("ASPNETCORE_TEST_CONTENTROOT_SAPB1_API", Path.Combine(root?.FullName ?? throw new DirectoryNotFoundException("SAPB1.Api not found."), "SAPB1.Api"));

Console.WriteLine("SIMULATION / DEMO MODE - NO LIVE SAP CONNECTION");
Console.WriteLine("Preparing made-up companies, rules and documents...");
using var world = new DemoWorld();
await world.SetUpAsync();
var api = world.Api.Factory.CreateClient();
var one = new SemaphoreSlim(1, 1); // one scenario at a time: they share the simulated world
var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
var page = new StreamReader(System.Reflection.Assembly.GetExecutingAssembly().GetManifestResourceStream("demo.html")!).ReadToEnd();

const string banner = "<style>body{padding-bottom:30px!important}</style><div id=\"demo-banner\" role=\"status\" style=\"position:fixed;left:0;right:0;bottom:0;z-index:2147483647;background:#b45309;color:#fff;" +
    "font:700 12px/30px system-ui,sans-serif;text-align:center;white-space:nowrap;overflow:hidden\">SIMULATION / DEMO MODE — NO LIVE SAP CONNECTION · <a href=\"/demo\" style=\"color:#fff\">demo controls</a></div>";

var listener = new HttpListener();
listener.Prefixes.Add($"http://127.0.0.1:{port}/"); // this machine only
listener.Start();
Console.WriteLine($"Open  http://127.0.0.1:{port}/demo   (Ctrl+C to stop; stopping removes all demo data)");

var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); listener.Stop(); };

while (!stop.IsCancellationRequested)
{
    HttpListenerContext context;
    try { context = await listener.GetContextAsync(); }
    catch (Exception) { break; }
    _ = Task.Run(() => Serve(context));
}
return;

async Task Serve(HttpListenerContext context)
{
    var request = context.Request;
    var response = context.Response;
    var path = request.Url!.AbsolutePath;
    try
    {
        // a page from elsewhere may not drive the demo
        if (request.HttpMethod != "GET" && request.Headers["Origin"] is { } origin && origin != $"http://127.0.0.1:{port}")
        {
            await Json(response, 403, new { message = "Refused." });
            return;
        }
        response.Headers["X-Content-Type-Options"] = "nosniff";
        response.Headers["X-Frame-Options"] = "SAMEORIGIN";

        if (path is "/demo" or "/demo/") await Send(response, 200, "text/html; charset=utf-8", Encoding.UTF8.GetBytes(page));
        else if (path == "/demo-api/state") await Json(response, 200, new
        {
            companies = DemoWorld.Companies.Select(c => new { code = c.Key, name = c.Value }),
            scenarios = DemoScenarios.All.Select(s => new { s.Id, s.Title, s.Shows }),
            mailReceived = world.Api.Smtp.Messages.Count
        });
        else if (path == "/demo-api/messages") await Send(response, 200, "application/json", Encoding.UTF8.GetBytes(Messages()));
        else if (path == "/demo-api/session")
        {
            var company = request.QueryString["company"] == DemoWorld.B ? DemoWorld.B : DemoWorld.A;
            var role = request.QueryString["role"] == "Viewer" ? "Viewer" : "Administrator";
            await Json(response, 200, new
            {
                token = world.Client(role, company).DefaultRequestHeaders.Authorization!.Parameter,
                user = new { username = role.ToLowerInvariant() + "-user", role, company, companyName = DemoWorld.Companies[company] }
            });
        }
        else if (path.StartsWith("/demo-api/run/", StringComparison.Ordinal) && request.HttpMethod == "POST")
        {
            await one.WaitAsync();
            try
            {
                var result = await DemoScenarios.RunAsync(world, path["/demo-api/run/".Length..]);
                Console.WriteLine($"{(result.Passed ? "ok  " : "FAIL")} {result.Id} {result.Problem}");
                await Json(response, 200, result);
            }
            finally { one.Release(); }
        }
        else if (path.StartsWith("/api/", StringComparison.Ordinal)) await Forward(request, response);
        else await StaticFile(path, response);
    }
    catch (KeyNotFoundException) { await Json(response, 404, new { message = "Not found." }); }
    catch (Exception ex)
    {
        Console.WriteLine($"{path}: {ex.GetType().Name}");
        try { await Json(response, 500, new { success = false, message = "The demo server could not answer." }); } catch (Exception) { /* the browser went away */ }
    }
    finally
    {
        try { response.Close(); } catch (Exception) { /* already closed */ }
    }
}

// Only what the notification screens need reaches the API. Everything else, including anything that could send mail outside the
// queue (test email, connection test, mail settings), does not exist in simulation mode.
async Task Forward(HttpListenerRequest request, HttpListenerResponse response)
{
    // judged on the decoded address, and exactly the normalised address is what gets forwarded
    var path = Uri.UnescapeDataString(request.Url!.AbsolutePath);
    var allowed = path is "/api/auth/me" or "/api/auth/logout" || path.StartsWith("/api/admin/notifications/", StringComparison.OrdinalIgnoreCase);
    if (path.Contains("test-send", StringComparison.OrdinalIgnoreCase))
    {
        await Json(response, 403, new { success = false, message = "Test sending is switched off in simulation mode. Use Preview, or run a scenario and look at the simulated mailbox." });
        return;
    }
    if (!allowed || path.Contains("..", StringComparison.Ordinal))
    {
        await Json(response, 404, new { success = false, message = "Not available in simulation mode." });
        return;
    }
    var forward = new HttpRequestMessage(new HttpMethod(request.HttpMethod), request.Url.PathAndQuery);
    if (request.HasEntityBody)
    {
        var body = new MemoryStream();
        await request.InputStream.CopyToAsync(body);
        if (body.Length > 1_000_000) { await Json(response, 413, new { success = false, message = "Too large." }); return; }
        forward.Content = new ByteArrayContent(body.ToArray());
        forward.Content.Headers.TryAddWithoutValidation("Content-Type", request.ContentType);
    }
    if (request.Headers["Authorization"] is { } auth) forward.Headers.TryAddWithoutValidation("Authorization", auth);
    var answer = await api.SendAsync(forward);
    await Send(response, (int)answer.StatusCode, answer.Content.Headers.ContentType?.ToString() ?? "application/json", await answer.Content.ReadAsByteArrayAsync());
}

// the newest queued messages of both companies, for the simulated mailbox. A Bcc is only ever counted, never shown
string Messages() => world.Api.Db.Scalar<string>(@"SELECT ISNULL((SELECT TOP 40 Id AS id, CompanyCode AS company, EventId AS eventId, ToAddresses AS [to], CcAddresses AS cc,
    CASE WHEN BccAddresses IS NULL THEN 0 ELSE 1 END AS hasBcc, Subject AS subject, BodyHtml AS body, Status AS status, CancelReason AS cancelReason, LastError AS note
    FROM dbo.NotificationQueue ORDER BY Id DESC FOR JSON PATH, INCLUDE_NULL_VALUES), N'[]')");

async Task StaticFile(string path, HttpListenerResponse response)
{
    var file = Path.GetFullPath(Path.Combine(web, Uri.UnescapeDataString(path).TrimStart('/')));
    if (!file.StartsWith(web + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || !File.Exists(file)) file = Path.Combine(web, "index.html");
    var type = Path.GetExtension(file).ToLowerInvariant() switch
    {
        ".html" => "text/html; charset=utf-8", ".js" => "text/javascript", ".css" => "text/css", ".json" or ".webmanifest" => "application/json",
        ".svg" => "image/svg+xml", ".png" => "image/png", ".jpg" => "image/jpeg", ".ico" => "image/x-icon", ".woff2" => "font/woff2", _ => "application/octet-stream"
    };
    var bytes = await File.ReadAllBytesAsync(file);
    if (type.StartsWith("text/html", StringComparison.Ordinal))
        bytes = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(bytes).Replace("</body>", banner + "</body>"));
    await Send(response, 200, type, bytes);
}

Task Json(HttpListenerResponse response, int status, object body) => Send(response, status, "application/json", JsonSerializer.SerializeToUtf8Bytes(body, json));

static async Task Send(HttpListenerResponse response, int status, string type, byte[] bytes)
{
    response.StatusCode = status;
    response.ContentType = type;
    response.ContentLength64 = bytes.Length;
    await response.OutputStream.WriteAsync(bytes);
}
