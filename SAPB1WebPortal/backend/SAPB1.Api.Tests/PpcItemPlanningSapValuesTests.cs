using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace SAPB1.Api.Tests;

/// <summary>
/// Item Planning shows what SAP holds for the minimum order quantity and the order multiple (OITM.MinOrdrQty, OITM.OrdrMulti; empty when 0), so the form can start
/// from them. They are read only; the planner's own values are stored separately and win. Made-up SAP data; nothing is written to SAP.
/// </summary>
[Collection("api")]
public sealed class PpcItemPlanningSapValuesTests : IClassFixture<PpcApi>
{
    private readonly PpcApi _api;
    private static readonly object Once = new();

    public PpcItemPlanningSapValuesTests(PpcApi api)
    {
        _api = api;
        _api.ClearMasters();
        lock (Once)
        {
            _api.ExecuteSap(@"
                DELETE FROM OITM WHERE ItemCode IN ('MOQ-SAP','MOQ-NONE','MOQ-OWN');
                INSERT INTO OITM (ItemCode, ItemName, InvntryUom, PrcrmntMtd, PrchseItem, InvntItem, Phantom, LeadTime, CardCode, MinOrdrQty, OrdrMulti) VALUES ('MOQ-SAP','With a MOQ','Nos','B','Y','Y','N',3,NULL,1000,25);
                INSERT INTO OITM (ItemCode, ItemName, InvntryUom, PrcrmntMtd, PrchseItem, InvntItem, Phantom, LeadTime, CardCode, MinOrdrQty, OrdrMulti) VALUES ('MOQ-NONE','Without','Nos','B','Y','Y','N',3,NULL,0,NULL);
                INSERT INTO OITM (ItemCode, ItemName, InvntryUom, PrcrmntMtd, PrchseItem, InvntItem, Phantom, LeadTime, CardCode, MinOrdrQty, OrdrMulti) VALUES ('MOQ-OWN','Planner sets her own','Nos','B','Y','Y','N',3,NULL,1000,25);");
        }
    }

    private HttpClient Admin => _api.Client();

    private async Task<JsonElement> Row(string code)
    {
        var res = await Admin.GetAsync($"/api/ppc/item-planning?search={code}&pageSize=10");
        res.EnsureSuccessStatusCode();
        var body = await res.Content.ReadFromJsonAsync<JsonElement>();
        return body.GetProperty("data").GetProperty("items").EnumerateArray().Single(i => i.GetProperty("itemCode").GetString() == code);
    }

    [Fact]
    public async Task The_list_carries_the_minimum_order_quantity_and_multiple_SAP_holds()
    {
        var sap = await Row("MOQ-SAP");
        Assert.Equal(1000m, sap.GetProperty("sapMinOrderQty").GetDecimal());
        Assert.Equal(25m, sap.GetProperty("sapOrderMultiple").GetDecimal());
        Assert.Equal(JsonValueKind.Null, sap.GetProperty("minOrderQty").ValueKind);   // nothing is saved in the portal yet
    }

    [Fact]
    public async Task Zero_or_empty_in_SAP_is_no_value_and_the_planners_own_value_is_stored_beside_SAPs()
    {
        var none = await Row("MOQ-NONE");
        Assert.Equal(JsonValueKind.Null, none.GetProperty("sapMinOrderQty").ValueKind);
        Assert.Equal(JsonValueKind.Null, none.GetProperty("sapOrderMultiple").ValueKind);

        var save = await Admin.PutAsJsonAsync("/api/ppc/item-planning/MOQ-OWN", new { method = "Purchase", planningEnabled = true, minOrderQty = 1500, version = 0 });
        save.EnsureSuccessStatusCode();
        var own = await Row("MOQ-OWN");
        Assert.Equal(1500m, own.GetProperty("minOrderQty").GetDecimal());
        Assert.Equal(1000m, own.GetProperty("sapMinOrderQty").GetDecimal());   // SAP's value is unchanged and still shown
    }
}
