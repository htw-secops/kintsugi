using Microsoft.EntityFrameworkCore;
using Kintsugi.Infrastructure.Persistence;

namespace Kintsugi.Tests.Infrastructure;

public class ModelSnapshotTests
{
    /// <summary>
    /// The migrations' snapshot must describe the model as it is, so the next <c>migrations add</c> produces only the
    /// next change. Nothing connects: the provider only builds the model.
    /// </summary>
    [Fact]
    public void TheModelHasNoChangesTheMigrationsDoNotCarry()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql("Host=localhost;Database=none;Username=none;Password=none")
            .Options;
        using var context = new ApplicationDbContext(options);

        Assert.False(context.Database.HasPendingModelChanges());
    }
}
