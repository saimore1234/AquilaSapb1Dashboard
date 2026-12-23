using Dapper;
using Microsoft.AspNetCore.Mvc;
using SAPB1.Api.Auth;
using System.Text.RegularExpressions;

namespace SAPB1.Api.Controllers;

public sealed partial class FieldServiceController
{
    public record SiteInput(string Site,string Code,string Contact,string Address,string Phone,string WhatsApp,string? Email,string? City=null,string? Region=null,string? Country=null,string? PostalCode=null);
    public record CustomerInput(int Id,int Version,string Name,string Category,string? BillingAddress,string? Gstin,
        string? Pan,string? Terms,bool Active,List<SiteInput> Sites);

    [HttpPost("customers"), RequirePermission("Service.Create")]
    public async Task<IActionResult> SaveCustomer(CustomerInput input)
    {
        if(input.Id!=0 && (await RoleAccessResolver.ResolveAsync(HttpContext))?.Allows("Service",null,"Edit")!=true)
            return Forbid();
        return await Write((db,tx)=>{
            Check(input.Sites is {Count:>0 and <=50} && input.Sites.All(x=>x!=null),"Provide 1–50 sites.");
            var p=new {Company,Me,input.Id,input.Version,Name=Field(input.Name,120),input.Active,
                Category=Field(input.Category,20),BillingAddress=Field(input.BillingAddress,240,false),
                Gstin=Field(input.Gstin,15,false).ToUpperInvariant(),Pan=Field(input.Pan,10,false).ToUpperInvariant(),
                Terms=Field(input.Terms,120,false)};
            Check(p.Category is "Company" or "Individual","Select a customer type.");
            Check((p.Gstin==""||Regex.IsMatch(p.Gstin,"^[A-Z0-9]{15}$")) &&
                (p.Pan==""||Regex.IsMatch(p.Pan,"^[A-Z]{5}[0-9]{4}[A-Z]$")),"Check GSTIN and PAN format.");
            Check(db.ExecuteScalar<int>("SELECT COUNT(*) FROM dbo.SvcCustomers WHERE Company=@Company AND Id<>@Id AND Name=@Name",p,tx)==0,
                "This customer already exists.");
            var sites=input.Sites.Select(s=>new SiteInput(Field(s.Site,100),Field(s.Code,10).ToUpperInvariant(),Field(s.Contact,120),
                Field(s.Address,240),Phone(s.Phone),Phone(s.WhatsApp),Field(s.Email,160,false),Field(s.City,100,false),Field(s.Region,100,false),Field(s.Country,100,false),Field(s.PostalCode,20,false))).ToList();
            Check(sites.Select(x=>x.Code).Distinct().Count()==sites.Count &&
                  sites.Select(x=>x.Site).Distinct(StringComparer.OrdinalIgnoreCase).Count()==sites.Count,"Use a unique site name and code per location.");
            foreach(var s in sites)
            {
                Check(Regex.IsMatch(s.Code,"^[A-Z0-9]{2,10}$"),"Site code must contain 2–10 letters or digits.");
                Check(string.IsNullOrEmpty(s.Email)||new System.ComponentModel.DataAnnotations.EmailAddressAttribute().IsValid(s.Email),"Invalid contact email.");
                Check(db.ExecuteScalar<int>(@"SELECT COUNT(*) FROM dbo.SvcSites WHERE Company=@Company AND CustomerId<>@Id
                    AND (WhatsApp IN (@Phone,@WhatsApp) OR Phone IN (@Phone,@WhatsApp))",new {Company,p.Id,s.Phone,s.WhatsApp},tx)==0,
                    "A contact number belongs to another service customer.");
            }
            int id=p.Id;
            if(id==0)
                id=db.QuerySingle<int>(@"INSERT dbo.SvcCustomers(Company,Name,Category,BillingAddress,Gstin,Pan,Terms,Active,ChangedBy)
                    OUTPUT inserted.Id VALUES(@Company,@Name,@Category,@BillingAddress,@Gstin,@Pan,@Terms,@Active,@Me)",p,tx);
            else
            {
                var old=db.QuerySingleOrDefault<string>("SELECT Name FROM dbo.SvcCustomers WHERE Company=@Company AND Id=@Id AND Version=@Version",p,tx);
                Check(old!=null,"Customer changed. Refresh before editing.");
                var existing=db.Query<string>("SELECT Code FROM dbo.SvcSites WHERE Company=@Company AND CustomerId=@Id",p,tx);
                Check(existing.All(code=>sites.Any(s=>s.Code==code)),"Keep existing site codes and locations.");
                Check(p.Active || db.ExecuteScalar<int>("SELECT COUNT(*) FROM dbo.SvcVisits WHERE Company=@Company AND Customer=@old AND State<>'Closed'",new {Company,old},tx)==0,
                    "Complete open visits before deactivating this customer.");
                db.Execute(@"UPDATE dbo.SvcCustomers SET Name=@Name,Category=@Category,BillingAddress=@BillingAddress,
                    Gstin=@Gstin,Pan=@Pan,Terms=@Terms,Active=@Active,Version=Version+1,ChangedBy=@Me,ChangedAt=SYSUTCDATETIME()
                    WHERE Company=@Company AND Id=@Id;
                    UPDATE dbo.SvcAssets SET Customer=@Name WHERE Company=@Company AND Customer=@old;
                    UPDATE dbo.SvcVisits SET Customer=@Name,Version=Version+1 WHERE Company=@Company AND Customer=@old",
                    new {Company,id,p.Name,p.Category,p.BillingAddress,p.Gstin,p.Pan,p.Terms,p.Active,Me,old},tx);
            }
            foreach(var s in sites)
            {
                var args=new {Company,id,p.Name,s.Site,s.Code,s.Contact,s.Address,s.Phone,s.WhatsApp,s.Email,s.City,s.Region,s.Country,s.PostalCode};
                Check(db.ExecuteScalar<int>(@"SELECT COUNT(*) FROM dbo.SvcVisits WHERE Company=@Company AND Customer=@Name AND Code=@Code
                    AND State NOT IN ('Closed','Planned') AND EXISTS(SELECT 1 FROM dbo.SvcAssets WHERE Company=@Company AND Customer=@Name AND Code=@Code AND Mobile<>@WhatsApp)",args,tx)==0,
                    "The WhatsApp contact is locked during an assigned visit.");
                Check(db.ExecuteScalar<int>("SELECT COUNT(*) FROM dbo.SvcSites WHERE Company=@Company AND CustomerId=@id AND Site=@Site AND Code<>@Code",args,tx)==0,
                    "Another location already uses that name.");
                db.Execute(@"UPDATE dbo.SvcSites SET Site=@Site,Contact=@Contact,Address=@Address,Phone=@Phone,WhatsApp=@WhatsApp,Email=@Email,City=@City,Region=@Region,Country=@Country,PostalCode=@PostalCode
                    WHERE Company=@Company AND CustomerId=@id AND Code=@Code;
                    IF @@ROWCOUNT=0 INSERT dbo.SvcSites(Company,CustomerId,Site,Code,Contact,Address,Phone,WhatsApp,Email,City,Region,Country,PostalCode)
                    VALUES(@Company,@id,@Site,@Code,@Contact,@Address,@Phone,@WhatsApp,@Email,@City,@Region,@Country,@PostalCode);
                    UPDATE dbo.SvcAssets SET Site=@Site,Mobile=@WhatsApp WHERE Company=@Company AND Customer=@Name AND Code=@Code;
                    UPDATE dbo.SvcVisits SET Site=@Site WHERE Company=@Company AND Customer=@Name AND Code=@Code;",args,tx);
            }
            return OkData(new {id});
        });
    }
}
