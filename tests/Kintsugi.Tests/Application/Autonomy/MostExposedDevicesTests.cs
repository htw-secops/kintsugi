using Kintsugi.Application.Autonomy.Queries.GetMostExposedDevices;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Tests.Application.Autonomy;

public class MostExposedDevicesTests
{
    private static Host H(string name) => new(name, "S-" + name, "Windows 11 Pro");

    [Fact]
    public void Top_ListsWorstFirst_LimitsToTake_AndCountsEveryDeviceWithAnExploitedCve()
    {
        var a = H("a"); var b = H("b"); var c = H("c"); var clean = H("clean");
        var open = new Dictionary<Guid, HashSet<string>>
        {
            [a.Id] = new() { "CVE-1" },
            [b.Id] = new() { "CVE-1", "CVE-2", "CVE-3" },
            [c.Id] = new() { "CVE-1", "CVE-2" },
        };

        var result = GetMostExposedDevicesQueryHandler.Top(new[] { a, b, c, clean }, open, take: 2);

        Assert.Equal(new[] { "b", "c" }, result.Devices.Select(d => d.Hostname));
        Assert.Equal(3, result.Devices[0].ExploitedCveCount);
        Assert.Equal(3, result.TotalDevices);   // a device with nothing open is not counted
    }
}
