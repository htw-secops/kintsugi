using Microsoft.EntityFrameworkCore;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;
using Kintsugi.Infrastructure.Persistence;
using Kintsugi.Infrastructure.Persistence.Repositories;

namespace Kintsugi.Tests.Application.Autonomy;

public class HostIdsWithEventTests
{
    private readonly ApplicationDbContext _db = new(new DbContextOptionsBuilder<ApplicationDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    [Fact]
    public async Task OnlyTheAskedKindWithinTheWindowCounts_WhateverElseIsHappening()
    {
        var now = DateTimeOffset.UtcNow;
        var updated = Guid.NewGuid();
        var tooOld = Guid.NewGuid();
        var otherKind = Guid.NewGuid();
        _db.HostEvents.Add(HostEvent.Record(updated, HostEventKind.OperatingSystemPatched, "macOS", now.AddHours(-2)));
        _db.HostEvents.Add(HostEvent.Record(updated, HostEventKind.OperatingSystemPatched, "macOS", now.AddHours(-1)));
        _db.HostEvents.Add(HostEvent.Record(tooOld, HostEventKind.OperatingSystemPatched, "macOS", now.AddHours(-30)));
        _db.HostEvents.Add(HostEvent.Record(otherKind, HostEventKind.ApplicationPatched, "Chrome", now.AddHours(-1)));
        await _db.SaveChangesAsync();

        var ids = await new HostEventRepository(_db)
            .GetHostIdsWithEventSinceAsync(HostEventKind.OperatingSystemPatched, now.AddHours(-24), CancellationToken.None);

        Assert.Equal([updated], ids);
    }
}
