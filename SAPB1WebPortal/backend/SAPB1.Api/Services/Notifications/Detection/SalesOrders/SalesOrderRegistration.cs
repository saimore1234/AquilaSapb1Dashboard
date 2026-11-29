using Microsoft.Extensions.DependencyInjection.Extensions;

namespace SAPB1.Api.Services.Notifications.Detection.SalesOrders;

public static class SalesOrderRegistration
{
    /// <summary>
    /// The one place sales order detection is switched on: it registers the detector and its delivery check, and makes the two events
    /// activatable. <b>The application does not call this.</b> The automated tests do, with made-up data. Connecting SAP means adding
    /// <c>builder.Services.AddSalesOrderDetection(SalesOrderRegistration.ReadOnlySqlSource);</c> in a later, approved release, after the
    /// read-only login and a test-company check.
    /// </summary>
    public static IServiceCollection AddSalesOrderDetection(this IServiceCollection services, Func<IServiceProvider, ISalesOrderSource> source)
    {
        services.TryAddScoped(source);
        services.AddScoped<IEventDetector, SalesOrderDetector>();
        services.AddScoped<IDeliveryRevalidator, SalesOrderRevalidator>();
        services.AddSingleton(new ConnectedEvents(SalesOrderEvents.All));
        return services;
    }

    /// <summary>The SQL reader on the background read-only connection, and on nothing else.</summary>
    public static ISalesOrderSource ReadOnlySqlSource(IServiceProvider services) =>
        new SqlSalesOrderSource(ActivatorUtilities.CreateInstance<BackgroundSapDirectory>(services).Connect);
}
