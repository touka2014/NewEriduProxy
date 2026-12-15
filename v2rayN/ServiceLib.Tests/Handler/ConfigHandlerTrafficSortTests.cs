using ServiceLib.Tests.CoreConfig;

namespace ServiceLib.Tests.Handler;

[NotInParallel]
public class ConfigHandlerTrafficSortTests
{
    [Test]
    [Arguments(nameof(EServerColName.TodayUp), 0, 2, 1)]
    [Arguments(nameof(EServerColName.TodayDown), 1, 2, 0)]
    [Arguments(nameof(EServerColName.TotalUp), 1, 0, 2)]
    [Arguments(nameof(EServerColName.TotalDown), 2, 0, 1)]
    public async Task SortServers_ByTraffic_PreservesProfileSettings(string column, int first, int second, int third)
    {
        TestDatabase.Initialize();
        SQLiteHelper.Instance.CreateTable<ServerStatItem>();
        var config = CoreConfigTestFactory.CreateConfig();
        var group = Guid.NewGuid().ToString("N");
        var nodes = Enumerable.Range(0, 3).Select(i => new ProfileItem
        {
            IndexId = $"{group}-{i}",
            Subid = group,
            ConfigType = EConfigType.SOCKS,
            Address = "127.0.0.1",
            Remarks = $"Node {i}",
            Port = 8000 + i
        }).ToArray();
        config.IndexId = nodes[1].IndexId;
        CoreConfigTestFactory.BindAppManagerConfig(config);
        long[] up = [9, 100, 30];
        long[] down = [210, 11, 64];
        long[] lifetimeUp = [321, 230, 1500];
        long[] lifetimeDown = [1600, 11000, 960];
        var stats = nodes.Select((node, i) => new ServerStatItem
        {
            IndexId = node.IndexId,
            DateNow = DateTime.Today.Ticks,
            TodayUp = up[i], TodayDown = down[i],
            TotalUp = lifetimeUp[i], TotalDown = lifetimeDown[i]
        }).ToArray();
        var profiles = ProfileExManager.Instance;
        try
        {
            await SQLiteHelper.Instance.InsertAllAsync(nodes);
            await SQLiteHelper.Instance.InsertAllAsync(stats);
            await profiles.Init();
            await StatisticsManager.Instance.Init(config, _ => Task.CompletedTask);
            for (var i = 0; i < nodes.Length; i++)
            {
                profiles.SetMixedPort(nodes[i].IndexId, 41321 + i);
                profiles.SetAllowLan(nodes[i].IndexId, i == 2);
            }
            foreach (var ascending in new[] { true, false })
            {
                await (await ConfigHandler.SortServers(config, group, column, ascending)).Should().BeEqualTo(0);
                int[] expected = ascending ? [first, second, third] : [third, second, first];
                for (var i = 0; i < nodes.Length; i++)
                {
                    await profiles.GetSort(nodes[expected[i]].IndexId).Should().BeEqualTo((i + 1) * 10);
                    await profiles.GetMixedPort(nodes[i].IndexId).Should().BeEqualTo(41321 + i);
                    await profiles.GetAllowLan(nodes[i].IndexId).Should().BeEqualTo(i == 2);
                }
                await config.IndexId.Should().BeEqualTo(nodes[1].IndexId);
            }
        }
        finally
        {
            foreach (var row in stats)
            {
                await SQLiteHelper.Instance.DeleteAsync(row);
            }
            foreach (var row in nodes)
            {
                await SQLiteHelper.Instance.DeleteAsync(row);
            }
            await profiles.RemoveAsync(nodes.Select(n => n.IndexId).ToHashSet());
        }
    }
}
