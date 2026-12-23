using System.Data;
using Dapper;
using Microsoft.Data.SqlClient;
using SAPB1.Api.Interfaces;

namespace SAPB1.Api.Services.Field;

// Only registered by the explicit Development launch profile.
public sealed class LocalServiceStore : ITestMailbox
{
    const string Master = @"Server=(localdb)\MSSQLLocalDB;Integrated Security=true;TrustServerCertificate=true;";
    public IDbConnection Connect() => new SqlConnection(Master+"Database=AquilaServicePortalTest;");
    readonly List<(DateTime At,ServiceMessage Message)> messages=new();
    public void Receive(ServiceMessage message)
    {
        lock(messages) {
            messages.Insert(0,(DateTime.UtcNow,message));
            if(messages.Count>200) messages.RemoveAt(200);
        }
    }
    public object Read(string company,string to)
    {
        lock(messages) return messages.Where(x=>x.Message.Company==company && x.Message.Recipient==to &&
            (x.Message.Code==null || x.At>DateTime.UtcNow.AddMinutes(-5)))
            .Select(x=>new {x.Message.Channel,x.Message.Text}).ToArray();
    }
    public void Prepare(string root,ICompanyRegistry registry)
    {
        using(var master=new SqlConnection(Master+"Database=master;"))
            master.Execute("IF DB_ID('AquilaServicePortalTest') IS NULL CREATE DATABASE AquilaServicePortalTest");
        using var db=Connect();
        db.Open();
        foreach(var file in new[]{"043_Service.sql","044_ServiceCustomers.sql","045_ServiceGeography.sql"})
            db.Execute(File.ReadAllText(Path.Combine(root,"db",file)).Split("-- PORTAL PERMISSIONS")[0]);
        var companies=registry.GetPublicCompanyList();
        if(companies.Count!=1) return;
        db.Execute("""
            SET XACT_ABORT ON;
            BEGIN TRAN;
            IF NOT EXISTS(SELECT 1 FROM dbo.SvcCustomers WITH(UPDLOCK,HOLDLOCK) WHERE Company=@company)
            BEGIN
              DECLARE @name nvarchar(120)='TEST - Pune Heights',@today date=CAST(GETDATE() AS date);
              INSERT dbo.SvcCustomers(Company,Name,ChangedBy) VALUES(@company,@name,'local-test');
              INSERT dbo.SvcSites(Company,CustomerId,Code,Site,Address,Contact,Phone,WhatsApp,City,Region,Country,PostalCode)
              VALUES(@company,SCOPE_IDENTITY(),'TEST','Test Site','Test Road','Test Contact','+12025550101','+12025550101','Pune','Maharashtra','India','411001');
              INSERT dbo.SvcAssets(Company,Customer,Mobile,OrderNo,Site,Code,Address,SubLocation,Serial,Item,Model,Coverage,Starts,Ends,CreatedBy)
              VALUES(@company,@name,'+12025550101','TEST-1001','Test Site','TEST','Test Road','Ground floor','TEST-001','Water purifier','RO Test','AMC',DATEADD(day,-30,@today),DATEADD(year,1,@today),'local-test');
              DECLARE @asset int=SCOPE_IDENTITY();
              INSERT dbo.SvcVisits(Company,Number,Customer,Site,Code,VisitDate,Kind,State,Reason)
              SELECT @company,CONCAT('SR-TEST-000',n),@name,'Test Site','TEST',DATEADD(day,d,@today),k,'Planned',reason
              FROM (VALUES(1,0,'Corrective','Test filter leak'),(2,2,'Preventive',NULL),(3,9,'Preventive',NULL)) x(n,d,k,reason);
              INSERT dbo.SvcLines(Company,VisitId,AssetId,VisitDate,Frequency)
              SELECT Company,Id,@asset,VisitDate,IIF(Kind='Preventive','Weekly','Corrective') FROM dbo.SvcVisits WHERE Company=@company AND Customer=@name;
              INSERT dbo.SvcHistory(Company,VisitId,Event,Actor,Details)
              SELECT Company,Id,'Scheduled','local-test','TEST-1001' FROM dbo.SvcVisits WHERE Company=@company AND Customer=@name;
            END
            COMMIT;
            """,new {company=companies.Single().Code});
    }
}
