// PREVIEW ONLY. The real planning (PPC) API behind a loopback port. Two modes, never mixed:
//   sap  (default)  REAL SAP data through a read-only login (SAP_SQL). Nothing is ever written to SAP; preview plans live in tempdb.
//   demo            made-up data only, when asked for by name.
// If SAP cannot be read, the SAP mode shows an error. It never falls back to made-up data.
//
//   usage: SAPB1.PpcDemoHost <folder with the built web app> [port] [sap|demo]
//   needs DEMO_SQL (a SQL Server for temporary tables) and, for sap, SAP_SQL (the read-only SAP connection string)
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using SAPB1.Api.Tests;

var web = Path.GetFullPath(args.Length > 0 ? args[0] : throw new ArgumentException("Give the folder with the built web app."));
var port = args.Length > 1 ? int.Parse(args[1]) : 5098;
var demo = args.Length > 2 && args[2].Equals("demo", StringComparison.OrdinalIgnoreCase);
if (args.Length > 2 && !demo && !args[2].Equals("sap", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("The mode is sap or demo.");
if (!File.Exists(Path.Combine(web, "index.html"))) throw new FileNotFoundException("The web app is not built: " + web);

var sql = Environment.GetEnvironmentVariable("DEMO_SQL") ?? throw new InvalidOperationException("Set DEMO_SQL. Only temporary tables in tempdb are used.");
Environment.SetEnvironmentVariable("PORTAL_TEST_SQL", sql); // the stand-in world forces the tempdb database
Environment.SetEnvironmentVariable("DEMO_SQL", null);
Environment.SetEnvironmentVariable("Serilog__MinimumLevel__Default", "Warning");
Environment.SetEnvironmentVariable("Hosting__LogFilePath", Path.Combine(Path.GetTempPath(), "sapb1-ppc-demo-logs", "demo-.log"));

var root = new DirectoryInfo(AppContext.BaseDirectory);
while (root is not null && !Directory.Exists(Path.Combine(root.FullName, "SAPB1.Api", "db"))) root = root.Parent;
Environment.SetEnvironmentVariable("ASPNETCORE_TEST_CONTENTROOT_SAPB1_API", Path.Combine(root?.FullName ?? throw new DirectoryNotFoundException("SAPB1.Api not found."), "SAPB1.Api"));

var sapSql = Environment.GetEnvironmentVariable("SAP_SQL");
Environment.SetEnvironmentVariable("SAP_SQL", null);

PpcApi? made = null;
var demoEntry = 1000;
SapPreviewWorld? real = null;
string? connectionError = null;
if (demo)
{
    Console.WriteLine("DEMO MODE - MADE-UP DATA - NO SAP CONNECTION");
    PpcApi.Today = DateTime.Today;
    PpcApi.RealClock = true;
    // the real automatic MRP synchronisation service runs in the preview, every 10 seconds, against the made-up SAP tables
    PpcApi.EnableMrpWorker = true;
    Environment.SetEnvironmentVariable("App__Mode", "Preview");
    Environment.SetEnvironmentVariable("Mrp__Sync__Enabled", "true");
    Environment.SetEnvironmentVariable("Mrp__Sync__IntervalSeconds", "10");
    Environment.SetEnvironmentVariable("Mrp__Sync__Companies", "AOPL");
    made = new PpcApi();
    made.InitServiceDemo();
    if (args.Contains("--check-openapi"))
    {
        var generator = (Swashbuckle.AspNetCore.Swagger.ISwaggerProvider)made.Factory.Services.GetService(typeof(Swashbuckle.AspNetCore.Swagger.ISwaggerProvider))!;
        var document = generator.GetSwagger("v1");
        Console.WriteLine($"OpenAPI verified: {document.Paths.Count} paths; service route={document.Paths.ContainsKey("/api/service")}");
        made.Dispose();
        return;
    }
    Seed(made);
    made.AddExplorerColumns();
    await SamplePlan(made.Client());
}
else
{
    Console.WriteLine("SAP READ-ONLY MODE");
    try
    {
        real = new SapPreviewWorld(sapSql ?? throw new InvalidOperationException("No read-only SAP connection is configured."), sql);
        Console.WriteLine($"Connected to {real.Database} as {real.Login}: verified to have no write permission.");
    }
    catch (Exception ex)
    {
        // never the connection string; never made-up data instead
        connectionError = ex is Microsoft.Data.SqlClient.SqlException s ? $"SQL Server could not be reached or refused the sign-in (error {s.Number})." : ex.Message;
        Console.WriteLine("SAP CONNECTION FAILED: " + connectionError);
    }
}

// real company data: a browser gets in only with the key printed here (or opened by the start script)
var key = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));
// demo only: a session per planning role, to see what each role may do (the API checks every action itself)
string[] roles = { "Administrator", "MrpApprover", "Planner", "PurchaseManager", "Supervisor", "MrpViewer", "StoreManager", "ProductionManager", "Operator" };
var tokenRoles = new System.Collections.Concurrent.ConcurrentDictionary<string, string>();
HttpClient Api() => demo ? made!.Factory.CreateClient() : real!.Factory.CreateClient();

var listener = new HttpListener();
listener.Prefixes.Add($"http://127.0.0.1:{port}/"); // this machine only
listener.Start();
Console.WriteLine($"Open  http://127.0.0.1:{port}/preview");
Console.WriteLine($"Access key: {key}");
Console.WriteLine("Ctrl+C to stop; stopping removes the preview's plans.");

var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); listener.Stop(); };
// the automatic MRP trigger is the API's own background service (MrpSyncWorker), switched on above for the preview
using var keepDemo = made;
using var keepReal = real;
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
        // a page from elsewhere may not drive the preview
        if (request.HttpMethod != "GET" && request.Headers["Origin"] is { } origin && origin != $"http://127.0.0.1:{port}")
        {
            await Json(response, 403, new { message = "Refused." });
            return;
        }
        response.Headers["X-Content-Type-Options"] = "nosniff";
        response.Headers["X-Frame-Options"] = "SAMEORIGIN";

        var signedIn = request.Cookies["ppc_preview"]?.Value is { } held && Same(held, key);
        if (path is "/preview" or "/preview/")
        {
            var given = request.QueryString["key"]?.Trim();
            if (given is not null && Same(given, key))
            {
                response.Headers.Add("Set-Cookie", $"ppc_preview={key}; HttpOnly; SameSite=Strict; Path=/");
                response.Headers["Referrer-Policy"] = "no-referrer";
                var asRole = demo && request.QueryString["role"] is { } r && roles.Contains(r) ? r : "Administrator";
                await Send(response, 200, "text/html; charset=utf-8", Encoding.UTF8.GetBytes(connectionError is null ? SignIn(asRole) : ErrorPage(connectionError)));
            }
            else if (signedIn) await Send(response, 200, "text/html; charset=utf-8", Encoding.UTF8.GetBytes(connectionError is null ? SignIn() : ErrorPage(connectionError)));
            else await Send(response, given is null ? 200 : 403, "text/html; charset=utf-8", Encoding.UTF8.GetBytes(KeyPage(given is not null)));
        }
        else if (path.StartsWith("/api/", StringComparison.Ordinal) && !signedIn) await Json(response, 403, new { success = false, message = "Open /preview and enter the access key first." });
        else if (path.StartsWith("/api/", StringComparison.Ordinal) && connectionError is not null) await Json(response, 503, new { success = false, message = "SAP connection failed: " + connectionError });
        else if (path == "/preview-status") await Json(response, signedIn ? 200 : 403, !signedIn ? new { } : (object)new
        {
            mode = demo ? "demo" : "sap", database = real?.Database, login = real?.Login, readOnly = !demo && connectionError is null, lastRead = real?.LastRead, error = connectionError
        });
        else if (demo && signedIn && request.HttpMethod == "POST" && path.StartsWith("/demo/sales-orders", StringComparison.Ordinal)) await DemoSalesOrder(request, response, path);
        else if (demo && signedIn && path=="/demo/service-inbox" && request.HttpMethod=="GET")
        {
            response.Headers["Cache-Control"]="no-store";
            var audience = request.QueryString["to"]=="Technician" ? "Technician" : "Customer";
            await Json(response,200,made!.Phones.Inbox.Reverse().Where(x=>x.Recipient==audience && x.Company=="AOPL")
                .Take(60).Select(x=>new { channel=x.Channel, text=x.Text, visitId=x.VisitId, recipient=x.Recipient }));
        }
        else if (demo && signedIn && path.StartsWith("/api/service", StringComparison.Ordinal)) await Forward(request,response);
        else if (path == "/api/auth/me") await Json(response, 200, new { success = true, data = Me(request) });
        else if (path.StartsWith("/api/ppc/", StringComparison.Ordinal) || path.StartsWith("/api/purchase/portal/", StringComparison.Ordinal)
            || path.StartsWith("/api/admin/series", StringComparison.Ordinal) || path.StartsWith("/api/series/", StringComparison.Ordinal)) await Forward(request, response);   // portal purchase documents from approved MRP buy quantities
        else if (path.StartsWith("/api/", StringComparison.Ordinal)) await Json(response, 404, new { success = false, message = "Not part of the planning preview." });
        else await StaticFile(path, response);
    }
    catch (Exception ex)
    {
        Console.WriteLine($"{path}: {ex.GetType().Name}");
        try { await Json(response, 500, new { success = false, message = "The preview server could not answer." }); } catch (Exception) { /* the browser went away */ }
    }
    finally
    {
        try { response.Close(); } catch (Exception) { /* already closed */ }
    }
}

// the browser is signed in to the made-up company only; this origin is separate from the real portal's
static bool Same(string a, string b) => System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));

static string Page(string body) => "<!doctype html><meta charset=\"utf-8\"><title>Planning preview</title><body style=\"font:15px system-ui;max-width:34rem;margin:4rem auto;padding:0 1rem\">" +
    "<div style=\"background:#b45309;color:#fff;padding:8px 12px;font-weight:700\">PREVIEW</div>" + body + "</body>";

static string KeyPage(bool wrong) => Page("<h2>Planning preview</h2><p>Enter the access key shown in the window that started the preview.</p>" +
    (wrong ? "<p style=\"color:#b91c1c\">That key is not right.</p>" : "") +
    "<form method=\"get\" action=\"/preview\"><input name=\"key\" type=\"password\" autofocus required style=\"font:inherit;padding:6px;width:100%\"> <button style=\"font:inherit;padding:6px 14px;margin-top:8px\">Open</button></form>");

static string ErrorPage(string error) => Page("<h2 style=\"color:#b91c1c\">SAP connection failed</h2><p>" + WebUtility.HtmlEncode(error) +
    "</p><p>No data is shown. The preview never replaces SAP data with made-up data.</p>");

// what the signed-in role may do, so the screens hide what the API would refuse
object Me(HttpListenerRequest request)
{
    var bearer = request.Headers["Authorization"]?.Replace("Bearer ", "", StringComparison.Ordinal);
    if (!demo || bearer is null || !tokenRoles.TryGetValue(bearer, out var role) || role == "Administrator")
        return new { isSuperUser = true, permissions = Array.Empty<string>(), pageRules = new Dictionary<string, bool>(), mustChangePassword = false };
    var access = PpcApi.Role(role);
    return new { isSuperUser = access.IsFullAccess, permissions = access.ModuleKeys.ToArray(), pageRules = access.PageRules, mustChangePassword = false };
}

string SignIn(string role = "Administrator")
{
    var token = (demo ? made!.Client(role) : real!.Client()).DefaultRequestHeaders.Authorization!.Parameter!;
    tokenRoles[token] = role;
    var user = JsonSerializer.Serialize(new { username = role == "Administrator" ? "preview-user" : role.ToLowerInvariant() + "-user", role, company = "AOPL", companyName = demo ? "DEMO - made-up data" : $"{real!.Database} (read only)" });
    return $"<!doctype html><meta charset=\"utf-8\"><title>Planning preview</title><script>localStorage.setItem('sapb1_token',{JsonSerializer.Serialize(token)});" +
           $"localStorage.setItem('sapb1_user',{JsonSerializer.Serialize(user)});location.replace('/ppc');</script>";
}

async Task Forward(HttpListenerRequest request, HttpListenerResponse response)
{
    var forward = new HttpRequestMessage(new HttpMethod(request.HttpMethod), request.Url!.PathAndQuery);
    if (request.HasEntityBody)
    {
        var body = new MemoryStream();
        await request.InputStream.CopyToAsync(body);
        if (body.Length > 1_000_000) { await Json(response, 413, new { success = false, message = "Too large." }); return; }
        forward.Content = new ByteArrayContent(body.ToArray());
        forward.Content.Headers.TryAddWithoutValidation("Content-Type", request.ContentType);
    }
    if (request.Headers["Authorization"] is { } auth) forward.Headers.TryAddWithoutValidation("Authorization", auth);
    // the API's own sign-in and permission checks apply to what the browser sends
    using var client = Api();
    client.Timeout = TimeSpan.FromMinutes(3);
    var answer = await client.SendAsync(forward);
    await Send(response, (int)answer.StatusCode, answer.Content.Headers.ContentType?.ToString() ?? "application/json", await answer.Content.ReadAsByteArrayAsync());
}

// the orange warning stays in both modes; the data badge says which data is on screen and when SAP was last read
string Banner()
{
    const string open = "<style>body{padding-bottom:30px!important}</style><div id=\"preview-banner\" role=\"status\" style=\"position:fixed;left:0;right:0;bottom:0;z-index:2147483647;background:#b45309;color:#fff;font:700 12px/30px system-ui,sans-serif;text-align:center;white-space:nowrap;overflow:hidden\">";
    if (demo) return open + "PREVIEW — DEMO MODE — MADE-UP DATA — NOT FROM SAP</div>";
    var database = WebUtility.HtmlEncode(real?.Database ?? "SAP");
    return open + $"PREVIEW · <span style=\"background:#fff;color:#166534;padding:1px 8px;border-radius:4px\">SAP LIVE DATA – READ ONLY</span> · {database} · <span id=\"preview-read\">not read yet</span> · plans are simulation only</div>" +
           "<script>const t=async()=>{try{const r=await fetch('/preview-status');const s=await r.json();if(s.lastRead)document.getElementById('preview-read').textContent='data read '+new Date(s.lastRead).toLocaleTimeString();}catch(e){}};t();setInterval(t,2000)</script>";
}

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
        bytes = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(bytes).Replace("</body>", Banner() + "</body>"));
    await Send(response, 200, type, bytes);
}

static Task Json(HttpListenerResponse response, int status, object body) => Send(response, status, "application/json", JsonSerializer.SerializeToUtf8Bytes(body, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

static async Task Send(HttpListenerResponse response, int status, string type, byte[] bytes)
{
    response.StatusCode = status;
    response.ContentType = type;
    response.ContentLength64 = bytes.Length;
    await response.OutputStream.WriteAsync(bytes);
}

// DEMO ONLY: plays "a sales order was submitted / amended / cancelled in SAP" on the made-up SAP tables, so the automatic MRP can be seen working.
//   POST /demo/sales-orders                {customerCode, customerName, lines: [{itemCode, quantity, days, warehouse}]}
//   POST /demo/sales-orders/{entry}/amend  {lineNum, quantity}
//   POST /demo/sales-orders/{entry}/cancel
async Task DemoSalesOrder(HttpListenerRequest request, HttpListenerResponse response, string path)
{
    static string Code(string? v) => v is not null && System.Text.RegularExpressions.Regex.IsMatch(v, "^[A-Za-z0-9._-]{1,50}$") ? v : throw new ArgumentException("Bad code.");
    static string Day(int days) => DateTime.Today.AddDays(days).ToString("yyyy-MM-dd");
    var body = request.HasEntityBody ? await JsonDocument.ParseAsync(request.InputStream) : JsonDocument.Parse("{}");
    var root = body.RootElement;
    var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
    try
    {
        if (parts.Length == 2)
        {
            var entry = Interlocked.Increment(ref demoEntry);
            var lines = root.GetProperty("lines").EnumerateArray().ToList();
            if (lines.Count is 0 or > 20) throw new ArgumentException("1 to 20 lines.");
            var customer = Code(root.TryGetProperty("customerCode", out var cc) ? cc.GetString() : "C2");
            var name = (root.TryGetProperty("customerName", out var cn) ? cn.GetString() : null) ?? "Demo customer";
            name = new string(name.Where(ch => char.IsLetterOrDigit(ch) || ch == ' ').Take(60).ToArray());
            var due = lines.Max(l => l.TryGetProperty("days", out var d) ? d.GetInt32() : 30);
            var sql = new StringBuilder($"INSERT INTO ORDR (DocEntry, DocNum, DocDate, DocDueDate, CardCode, CardName, CANCELED, DocStatus) VALUES ({entry},{entry + 4000},'{Day(0)}','{Day(due)}','{customer}','{name}','N','O');");
            for (var i = 0; i < lines.Count; i++)
            {
                var item = Code(lines[i].GetProperty("itemCode").GetString());
                var qty = lines[i].GetProperty("quantity").GetDecimal();
                if (qty <= 0 || qty > 1_000_000) throw new ArgumentException("Bad quantity.");
                var days = lines[i].TryGetProperty("days", out var d) ? Math.Clamp(d.GetInt32(), 0, 365) : 30;
                var wh = Code(lines[i].TryGetProperty("warehouse", out var w) ? w.GetString() : "W1");
                var q = qty.ToString(System.Globalization.CultureInfo.InvariantCulture);
                sql.Append($"INSERT INTO RDR1 (DocEntry, LineNum, ShipDate, ItemCode, WhsCode, Quantity, OpenInvQty, LineStatus) VALUES ({entry},{i},'{Day(days)}','{item}','{wh}',{q},{q},'O');");
                // SAP commits the ordered quantity
                sql.Append($"IF EXISTS (SELECT 1 FROM OITW WHERE ItemCode = '{item}' AND WhsCode = '{wh}') UPDATE OITW SET IsCommited = IsCommited + {q} WHERE ItemCode = '{item}' AND WhsCode = '{wh}' ELSE INSERT INTO OITW (ItemCode, WhsCode, OnHand, IsCommited, MinStock) VALUES ('{item}','{wh}',0,{q},0);");
            }
            made!.ExecuteSap(sql.ToString());
            await Json(response, 200, new { success = true, data = new { docEntry = entry, docNum = entry + 4000 } });
        }
        else if (parts.Length == 4 && int.TryParse(parts[2], out var entry))
        {
            if (parts[3] == "cancel") made!.ExecuteSap($"UPDATE ORDR SET CANCELED = 'Y' WHERE DocEntry = {entry};");
            else if (parts[3] == "amend")
            {
                var line = root.GetProperty("lineNum").GetInt32();
                var q = root.GetProperty("quantity").GetDecimal().ToString(System.Globalization.CultureInfo.InvariantCulture);
                made!.ExecuteSap($"UPDATE RDR1 SET Quantity = {q}, OpenInvQty = {q} WHERE DocEntry = {entry} AND LineNum = {line};");
            }
            else throw new ArgumentException("amend or cancel");
            await Json(response, 200, new { success = true, data = true });
        }
        else await Json(response, 404, new { success = false, message = "Unknown." });
    }
    catch (Exception ex) when (ex is ArgumentException or KeyNotFoundException or InvalidOperationException or FormatException or Microsoft.Data.SqlClient.SqlException)
    {
        await Json(response, 400, new { success = false, message = ex.Message });
    }
}

// a few more made-up products, orders and production orders around today, on top of the test world's FG / SUB / RM items
static void Seed(PpcApi world)
{
    static string D(int days) => $"'{DateTime.Today.AddDays(days):yyyy-MM-dd}'";
    world.ExecuteSap($@"
        INSERT INTO OCRD VALUES ('C2','Demo Perfumes'), ('C3','Demo Aromatics'), ('V2','Demo Chemicals Supply');
        INSERT INTO OWHS (WhsCode) VALUES ('W2');
        INSERT INTO OITM (ItemCode, ItemName, InvntryUom, PrcrmntMtd, PrchseItem, InvntItem, Phantom, LeadTime, CardCode) VALUES ('DEMO-ROSE','Demo rose compound','Kg','M','N','Y','N',6,NULL), ('DEMO-MUSK','Demo musk compound','Kg','M','N','Y','N',8,NULL),
            ('DEMO-BASE','Demo base blend','Kg','M','N','Y','N',3,NULL), ('DEMO-ETHANOL','Demo solvent','Kg','B','Y','Y','N',7,'V2'),
            ('DEMO-OIL','Demo essential oil','Kg','B','Y','Y','N',25,'V2'), ('DEMO-DRUM','Demo drum 25 kg','Nos','B','Y','Y','N',10,'V2');
        INSERT INTO OITT VALUES ('DEMO-ROSE','P',100,'W1'), ('DEMO-MUSK','P',100,'W1'), ('DEMO-BASE','P',100,'W1');
        INSERT INTO ITT1 VALUES ('DEMO-ROSE',0,'DEMO-BASE',60,'W1',4), ('DEMO-ROSE',1,'DEMO-OIL',40,'W1',4), ('DEMO-ROSE',2,'DEMO-DRUM',4,'W1',4),
            ('DEMO-MUSK',0,'DEMO-BASE',80,'W1',4), ('DEMO-MUSK',1,'DEMO-OIL',20,'W1',4), ('DEMO-MUSK',2,'DEMO-DRUM',4,'W1',4),
            ('DEMO-BASE',0,'DEMO-ETHANOL',90,'W1',4), ('DEMO-BASE',1,'DEMO-OIL',10,'W1',4);
        INSERT INTO OITW (ItemCode, WhsCode, OnHand, IsCommited, MinStock) VALUES ('DEMO-ROSE','W1',120,900,0), ('DEMO-MUSK','W1',50,700,0), ('DEMO-BASE','W1',200,0,50), ('DEMO-ETHANOL','W1',400,0,100), ('DEMO-OIL','W1',90,0,20), ('DEMO-DRUM','W1',15,0,10);
        INSERT INTO ORDR VALUES (10,2001,{D(-12)},{D(14)},'C2','Demo Perfumes','N','O'), (11,2002,{D(-8)},{D(25)},'C3','Demo Aromatics','N','O'),
            (12,2003,{D(-3)},{D(40)},'C2','Demo Perfumes','N','O'), (13,2004,{D(-1)},{D(55)},'C3','Demo Aromatics','N','O');
        INSERT INTO RDR1 VALUES (10,0,{D(14)},'DEMO-ROSE','W1',500,500,'O'), (11,0,{D(25)},'DEMO-MUSK','W1',700,700,'O'),
            (12,0,{D(40)},'DEMO-ROSE','W1',400,400,'O'), (13,0,{D(55)},'DEMO-BASE','W1',300,300,'O');
        INSERT INTO OWOR VALUES
            (101,7001,'DEMO-ROSE',300,0,'P','S',{D(-2)},{D(2)},{D(12)},2,'W1',2001,10,'C2'),
            (102,7002,'DEMO-MUSK',400,150,'R','S',{D(-20)},{D(-15)},{D(-3)},1,'W1',NULL,NULL,NULL),
            (103,7003,'DEMO-BASE',500,200,'R','S',{D(-10)},{D(-6)},{D(4)},3,'W1',NULL,NULL,NULL),
            (104,7004,'DEMO-MUSK',250,0,'P','S',{D(0)},{D(10)},{D(22)},NULL,'W1',2002,11,'C3'),
            (105,7005,'DEMO-ROSE',200,200,'L','S',{D(-75)},{D(-70)},{D(-60)},2,'W1',NULL,NULL,NULL),
            (106,7006,'DEMO-BASE',350,350,'L','S',{D(-50)},{D(-45)},{D(-35)},3,'W1',NULL,NULL,NULL),
            (107,7007,'DEMO-ROSE',150,0,'R','S',{D(-4)},{D(0)},{D(1)},1,'W1',NULL,NULL,NULL),
            (108,7008,'DEMO-MUSK',100,0,'P','S',{D(0)},{D(30)},{D(48)},NULL,'W1',NULL,NULL,NULL);
        INSERT INTO WOR1 VALUES (102,'DEMO-OIL','W1',80,30,4), (102,'DEMO-DRUM','W1',16,6,4), (103,'DEMO-ETHANOL','W1',450,180,4), (101,'DEMO-OIL','W1',120,0,4), (101,'DEMO-DRUM','W1',12,0,4), (107,'DEMO-OIL','W1',60,0,4);
        INSERT INTO OPOR VALUES (31,'N','O',{D(9)});
        INSERT INTO POR1 VALUES (31,'DEMO-OIL','W1',{D(9)},150,'O'), (31,'DEMO-ETHANOL','W1',{D(9)},500,'O');
        -- batch selection: a batch-managed resin with three batches in W1 (one of them expired) and a product made from it
        INSERT INTO OITM (ItemCode, ItemName, InvntryUom, PrcrmntMtd, PrchseItem, InvntItem, Phantom, LeadTime, CardCode, ManBtchNum) VALUES
            ('DEMO-RESIN','Demo resin (batch managed)','Kg','B','Y','Y','N',12,'V2','Y'), ('DEMO-AMBER','Demo amber accord','Kg','M','N','Y','N',4,NULL,'N'), ('DEMO-GEL','Demo gel (batch managed)','Kg','M','N','Y','N',4,NULL,'Y');
        INSERT INTO OITW (ItemCode, WhsCode, OnHand, IsCommited, MinStock) VALUES ('DEMO-RESIN','W1',500,0,0), ('DEMO-AMBER','W1',0,0,0), ('DEMO-GEL','W1',0,0,0);
        INSERT INTO OBTN (ItemCode, SysNumber, DistNumber, ExpDate, InDate, MnfDate, Status) VALUES
            ('DEMO-RESIN',1,'RES-A',{D(40)},{D(-60)},{D(-70)},'0'), ('DEMO-RESIN',2,'RES-B',{D(120)},{D(-20)},{D(-25)},'0'), ('DEMO-RESIN',3,'RES-OLD',{D(-5)},{D(-200)},{D(-210)},'0');
        INSERT INTO OBTQ (ItemCode, SysNumber, WhsCode, Quantity, CommitQty) VALUES ('DEMO-RESIN',1,'W1',200,0), ('DEMO-RESIN',2,'W1',250,0), ('DEMO-RESIN',3,'W1',50,0);");
}

// one draft plan, made through the real endpoint, so the plan list and the Gantt are not empty
static async Task SamplePlan(HttpClient api)
{
    var response = await api.PostAsJsonAsync("/api/ppc/plans", new
    {
        name = "Preview plan (made-up)", priority = "High", periodFrom = DateTime.Today.ToString("yyyy-MM-dd"), periodTo = DateTime.Today.AddDays(60).ToString("yyyy-MM-dd"),
        lines = new[] { new { soDocEntry = 10, soLineNum = 0, quantity = 200 }, new { soDocEntry = 11, soLineNum = 0, quantity = 450 }, new { soDocEntry = 12, soLineNum = 0, quantity = 400 } }
    });
    if (!response.IsSuccessStatusCode) throw new InvalidOperationException("The sample plan could not be made: " + await response.Content.ReadAsStringAsync());
}
