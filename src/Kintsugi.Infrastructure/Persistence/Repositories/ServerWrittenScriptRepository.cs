using Microsoft.EntityFrameworkCore;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Infrastructure.Persistence.Repositories;

public class ServerWrittenScriptRepository : IServerWrittenScriptRepository
{
    private readonly ApplicationDbContext _context;

    public ServerWrittenScriptRepository(ApplicationDbContext context)
    {
        _context = context;
    }

    public async Task<IReadOnlyCollection<string>> GetHashesAsync(CancellationToken cancellationToken) =>
        await _context.ServerWrittenScripts.AsNoTracking().Select(s => s.Sha256).ToListAsync(cancellationToken);

    public async Task AddAsync(ServerWrittenScript script, CancellationToken cancellationToken) =>
        await _context.ServerWrittenScripts.AddAsync(script, cancellationToken);
}
