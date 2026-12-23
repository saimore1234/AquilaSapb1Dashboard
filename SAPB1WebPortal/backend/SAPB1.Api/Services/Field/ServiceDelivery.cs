using System.Data;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Dapper;
using Microsoft.AspNetCore.DataProtection;
using SAPB1.Api.Interfaces;

namespace SAPB1.Api.Services.Field;

public record ServiceMessage(string Company, int VisitId, string Channel, string Recipient, string Event, string Phone, string Text, string? Code);
// The local demo test host supplies a sink. Production never exposes a message inbox.
public interface ITestMailbox { void Receive(ServiceMessage message); }

public sealed class ServiceDelivery(IPortalConnectionFactory portal, IDataProtectionProvider keys, IConfiguration config,
    IHttpClientFactory clients, IEnumerable<ITestMailbox> mailboxes, ILogger<ServiceDelivery> log)
{
    private readonly IDataProtector protector=keys.CreateProtector("Service.Outbox.v1");
    private readonly ITestMailbox? mailbox=mailboxes.SingleOrDefault();
    public LocalServiceStore? Local => mailbox as LocalServiceStore;
    public IDbConnection Connect() => Local?.Connect() ?? portal.CreateConnection();
    public bool Demo => mailbox!=null;
    // An explicit sandbox opt-in can route only the approved test number's OTP out of the demo.
    public bool Sandbox => Local==null && Demo && string.Equals(Setting("SandboxEnabled"),"true",StringComparison.OrdinalIgnoreCase) && Ready &&
        !string.IsNullOrWhiteSpace(Setting("TestNumber")) && !string.IsNullOrWhiteSpace(Setting("WhatsAppFrom")) &&
        !string.IsNullOrWhiteSpace(Setting("OtpSid"));
    public bool AllowsCode(string phone) => !Sandbox || phone==Setting("TestNumber");
    private string? Setting(string key)=>config["ServiceMessages:"+key]?.Trim();
    private bool Ready => string.Equals(Setting("Enabled"),"true",StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(Setting("AccountSid")) && !string.IsNullOrEmpty(Setting("AuthToken"));
    public string[] Channels => Demo ? ["SMS","WhatsApp"] : !Ready ? [] :
        new[]{"SMS","WhatsApp"}.Where(c=>!string.IsNullOrEmpty(Setting(c+"From")) &&
            (c=="SMS" || (!string.IsNullOrEmpty(Setting("UpdateSid")) && !string.IsNullOrEmpty(Setting("OtpSid"))))).ToArray();

    public void Enqueue(IDbConnection db,IDbTransaction tx,string company,int id,string phone,string recipient,string eventName,string text,string? code,string? smsPhone=null)
    {
        if(eventName is "Verification" or "Rework" or "Closed")
            db.Execute(@"UPDATE dbo.SvcMessages SET Status='Superseded',ProtectedPayload=NULL
                WHERE Company=@company AND VisitId=@id AND Event='Verification' AND Status='Queued'",new {company,id},tx);
        foreach(var channel in new[]{"SMS","WhatsApp"})
        {
            if(code!=null && channel!="WhatsApp") continue;
            var enabled=Channels.Contains(channel);
            var msg=new ServiceMessage(company,id,channel,recipient,eventName,channel=="SMS"?smsPhone??phone:phone,text,code);
            db.Execute(@"INSERT dbo.SvcMessages(Company,VisitId,Channel,Recipient,Event,Status,ProtectedPayload)
                VALUES(@company,@id,@channel,@recipient,@eventName,@status,@payload)",
                new {company,id,channel,recipient,eventName,status=enabled?"Queued":"Not configured",
                    payload=enabled?protector.Protect(JsonSerializer.Serialize(msg)):null},tx);
        }
    }

    private async Task<string> Deliver(ServiceMessage message)
    {
        if(mailbox!=null && !(Sandbox && message.Code!=null)) { mailbox.Receive(message); return "Simulated"; }
        if (Sandbox && !AllowsCode(message.Phone)) return "Blocked";
        if(!Channels.Contains(message.Channel)) return "Not configured";
        var sid=Setting("AccountSid")!;
        var wa=message.Channel=="WhatsApp";
        var prefix=wa?"whatsapp:":"";
        var fields=new Dictionary<string,string>{
            ["To"]=prefix+message.Phone,["From"]=prefix+Setting(message.Channel+"From")
        };
        if(wa)
        {
            fields["ContentSid"]=Setting(message.Code==null?"UpdateSid":"OtpSid")!;
            fields["ContentVariables"]=JsonSerializer.Serialize(Sandbox ? new Dictionary<string,string>{{"1","Service"},{"2",message.Code!}}
                : new Dictionary<string,string>{{"1",message.Code??message.Text}});
        }
        else fields["Body"]=message.Text;
        using var req=new HttpRequestMessage(HttpMethod.Post,
            $"https://api.twilio.com/2010-04-01/Accounts/{Uri.EscapeDataString(sid)}/Messages.json");
        req.Headers.Authorization=new AuthenticationHeaderValue("Basic",Convert.ToBase64String(Encoding.ASCII.GetBytes(sid+":"+Setting("AuthToken"))));
        req.Content=new FormUrlEncodedContent(fields);
        using var client=clients.CreateClient("ServiceDelivery");
        client.Timeout=TimeSpan.FromSeconds(12);
        using var response=await client.SendAsync(req);
        if(response.IsSuccessStatusCode) return "Accepted";
        return (int)response.StatusCode==429?"Queued":"Failed";
    }

    public async Task Process(string? company)
    {
        if(!Demo && !Ready) return;
        try
        {
            using var db=Connect();
            for(int i=0;i<20;i++)
            {
                var row=await db.QuerySingleOrDefaultAsync<Row>(@"
                    ;WITH pending AS (SELECT TOP(1) * FROM dbo.SvcMessages WITH(UPDLOCK,READPAST,ROWLOCK)
                      WHERE Status='Queued' AND RetryAt<=SYSUTCDATETIME() AND (@company IS NULL OR Company=@company) ORDER BY Id)
                    UPDATE pending SET Status='Sending',Attempts=Attempts+1
                    OUTPUT inserted.Id,inserted.ProtectedPayload,inserted.Attempts,inserted.CreatedAt",new {company});
                if(row==null) return;
                string status;
                try
                {
                    var message=JsonSerializer.Deserialize<ServiceMessage>(protector.Unprotect(row.ProtectedPayload))!;
                    status=message.Code!=null && row.CreatedAt.AddMinutes(5)<=DateTime.UtcNow?"Expired":await Deliver(message);
                    if(status=="Queued" && row.Attempts>=3) status="Failed";
                }
                catch { status="Unconfirmed"; }
                await db.ExecuteAsync(@"UPDATE dbo.SvcMessages SET Status=@status,RetryAt=DATEADD(second,30,SYSUTCDATETIME()),
                    ProtectedPayload=CASE WHEN @status='Queued' THEN ProtectedPayload ELSE NULL END WHERE Id=@Id AND Status='Sending'",
                    new {status,row.Id});
            }
        }
        catch(Exception ex) { log.LogError("Service dispatch failed ({Kind})",ex.GetType().Name); }
    }
    private sealed class Row
    {
        public long Id {get;set;}
        public string ProtectedPayload {get;set;}="";
        public int Attempts {get;set;}
        public DateTime CreatedAt {get;set;}
    }
}

public sealed class ServiceDispatcher(IServiceScopeFactory scopes) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer=new PeriodicTimer(TimeSpan.FromSeconds(10));
        while(await timer.WaitForNextTickAsync(stoppingToken))
        {
            using var scope=scopes.CreateScope();
            await scope.ServiceProvider.GetRequiredService<ServiceDelivery>().Process(null);
        }
    }
}
