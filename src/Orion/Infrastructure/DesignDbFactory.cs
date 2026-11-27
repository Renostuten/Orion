using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Orion.Infrastructure;

internal sealed class DesignDbFactory : IDesignTimeDbContextFactory<OrionDb>
{
    public OrionDb CreateDbContext(string[] args) => new(new DbContextOptionsBuilder<OrionDb>()
        .UseNpgsql("Host=127.0.0.1;Port=5437;Database=orion;Username=orion").Options);
}
