using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Kintsugi.Domain.Entities;
using Kintsugi.Infrastructure.Persistence;
using Kintsugi.Infrastructure.Persistence.Migrations;

namespace Kintsugi.Tests.Infrastructure;

public class NativeKevDetectionClockMigrationTests
{
    [Fact]
    public void TheUpgradeKeepsDetectionClocksAndRequiresExistingVersionsToBeChecked()
    {
        var migration = new NativeKevDetectionClock();
        Assert.All(migration.UpOperations, op => Assert.True(op is AddColumnOperation or CreateTableOperation));
        var columns = migration.UpOperations.OfType<AddColumnOperation>().ToList();
        var applied = Assert.Single(columns, c => c.Table == "cpe_assessments" && c.Name == "ApplicabilityCheckedUtc");
        Assert.True(applied.IsNullable);
        Assert.Null(applied.DefaultValue);
        Assert.Equal("timestamp with time zone", applied.ColumnType);
        var pending = Assert.Single(columns, c => c.Table == "cpe_mappings" && c.Name == "ReconfirmationPending");
        Assert.False(Assert.IsType<bool>(pending.DefaultValue));
        Assert.True(Assert.Single(columns, c => c.Table == "kev_backlog_snapshots" && c.Name == "Basis").IsNullable);
        Assert.Equal("kev_exposure_refresh", Assert.Single(migration.UpOperations.OfType<CreateTableOperation>()).Name);

        var target = migration.TargetModel;
        Assert.NotNull(target.FindEntityType(typeof(HostKevExposure).FullName!)?.FindProperty("FirstSeenUtc"));
        Assert.NotNull(target.FindEntityType(typeof(Vulnerability).FullName!)?.FindProperty("VulnCheckAddedUtc"));
        Assert.Null(target.FindEntityType("Kintsugi.Domain.Entities.HostKevFinding"));
    }

    [Fact]
    public void PostgreSqlModelAndMigrationSnapshotAgree()
    {
        // This compares the models in memory. It never opens a database connection.
        using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql("Host=localhost;Database=unused").Options);
        Assert.False(db.Database.HasPendingModelChanges());
    }
}
