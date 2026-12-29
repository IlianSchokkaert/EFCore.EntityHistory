using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace EFCore.EntityHistory.Tests;

/// <summary>
/// Uses the generated model in the folder CompiledModel. Make it again after a change to these classes or to the log table,
/// in the folder of this project:
/// dotnet ef dbcontext optimize -c CompiledContext -o CompiledModel -n EFCore.EntityHistory.Tests.CompiledModel
/// </summary>
public class CompiledContext(DbContextOptions<CompiledContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<GiftCard>().Property(g => g.Balance).HasPrecision(18, 2);
        modelBuilder.Entity<ShopItem>();
        modelBuilder.Entity<SetItem>();
        modelBuilder.Entity<ItemPhoto>().HasOne<ShopItem>().WithMany().HasForeignKey(p => p.ShopItemId);
        modelBuilder.AddEntityHistory();
    }
}

public class CompiledContextFactory : IDesignTimeDbContextFactory<CompiledContext>
{
    public CompiledContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<CompiledContext>().UseSqlServer().Options);
}
