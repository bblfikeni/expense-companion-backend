using Microsoft.EntityFrameworkCore;

namespace Companion.Data.Repositories;

internal sealed class DatabaseSchemaRepository(CompanionDbContext db)
{
    public async Task<List<string>> GetPendingMigrationsAsync(CancellationToken ct)
        => (await db.Database.GetPendingMigrationsAsync(ct)).ToList();

    public Task MigrateAsync(CancellationToken ct) => db.Database.MigrateAsync(ct);
}
