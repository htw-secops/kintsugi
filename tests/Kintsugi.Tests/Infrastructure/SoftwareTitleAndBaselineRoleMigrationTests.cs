using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Kintsugi.Domain.Enums;
using Kintsugi.Infrastructure.Persistence.Migrations;

namespace Kintsugi.Tests.Infrastructure;

/// <summary>
/// IP-1141: every software title and baseline stored before servers had their own rules becomes an end-user one. The
/// default must be the enum's name, which is how Role is stored: EF's generated "" is no HostRole, and every existing
/// row would fail to load.
/// </summary>
public class SoftwareTitleAndBaselineRoleMigrationTests
{
    [Theory]
    [InlineData("software_titles")]
    [InlineData("baselines")]
    public void EveryExistingRow_BecomesAnEndUserOne(string table)
    {
        var column = Assert.Single(
            new AddSoftwareTitleAndBaselineRole().UpOperations.OfType<AddColumnOperation>(),
            c => c.Table == table && c.Name == "Role");

        Assert.False(column.IsNullable);
        Assert.Equal(nameof(HostRole.EndUserDevice), column.DefaultValue);
        Assert.True(Enum.TryParse<HostRole>((string)column.DefaultValue!, out var role) && role == HostRole.EndUserDevice);
    }

    [Fact]
    public void ATitlesUniqueKey_GainsTheRole()
    {
        var index = Assert.Single(new AddSoftwareTitleAndBaselineRole().UpOperations.OfType<CreateIndexOperation>());

        Assert.True(index.IsUnique);
        Assert.Equal(["Name", "Platform", "Role"], index.Columns);
    }
}
