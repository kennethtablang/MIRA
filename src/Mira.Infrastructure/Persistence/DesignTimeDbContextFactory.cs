using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Mira.Infrastructure.Persistence;

/// <summary>Used only by <c>dotnet ef</c> to create migrations.</summary>
internal sealed class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<MiraDbContext>
{
    public MiraDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<MiraDbContext>().UseSqlite("Data Source=design-time.db").Options);
}
