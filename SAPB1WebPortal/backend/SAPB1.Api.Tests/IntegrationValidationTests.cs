using SAPB1.Api.Tests.Demo;
using Xunit;
using Xunit.Abstractions;

namespace SAPB1.Api.Tests;

/// <summary>
/// Phase 5F: every scenario end to end on simulated sources and a mail server inside the process, in one world and in order, then
/// all again to show they can be repeated in a demonstration.
/// </summary>
[Collection("api")]
public sealed class IntegrationValidationTests
{
    private readonly ITestOutputHelper _out;
    public IntegrationValidationTests(ITestOutputHelper output) => _out = output;

    [Fact]
    public async Task Every_scenario_passes_and_can_be_run_a_second_time()
    {
        using var world = new DemoWorld();
        await world.SetUpAsync();
        var failures = new List<string>();
        for (var round = 1; round <= 2; round++)
            foreach (var scenario in DemoScenarios.All)
            {
                var result = await DemoScenarios.RunAsync(world, scenario.Id);
                _out.WriteLine($"round {round} {(result.Passed ? "pass" : "FAIL")} {result.Id} {result.Problem}");
                if (!result.Passed) failures.Add($"round {round} {result.Id}: {result.Problem}");
            }
        Assert.True(failures.Count == 0, "\n" + string.Join("\n", failures));
        // nothing that existed before the rules were switched on was ever announced
        Assert.Equal(0, world.Api.Db.Scalar<int>("SELECT COUNT(*) FROM dbo.NotificationQueue WHERE EventReference IN ('ORDR:1', 'OINV:1')"));
        // and every address anything went to is an example address
        Assert.All(world.Api.Smtp.Recipients, line => Assert.Contains("-example.com", line));
    }
}
