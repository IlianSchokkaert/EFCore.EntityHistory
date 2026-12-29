using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace EFCore.EntityHistory.Tests;

/// <summary>The in-memory provider, which applications use in their unit tests.</summary>
public class InMemoryTests
{
    [Fact]
    public async Task A_parent_that_is_not_loaded_is_found_on_the_in_memory_provider()
    {
        var name = Guid.NewGuid().ToString(); // made here, so that both scopes get the same database
        await using var services = new ServiceCollection()
            .AddDbContext<MemoryContext>(o => o.UseInMemoryDatabase(name))
            .AddEntityHistory<MemoryContext>()
            .BuildServiceProvider(validateScopes: true);

        var order = new MemoryOrder();
        var line = new MemoryLine { OrderId = order.Id };
        await using (var first = services.CreateAsyncScope())
        {
            var context = first.ServiceProvider.GetRequiredService<MemoryContext>();
            context.AddRange(order, line);
            await context.SaveChangesAsync();
        }

        var note = new MemoryNote { LineId = line.Id };
        await using (var second = services.CreateAsyncScope())
        {
            var context = second.ServiceProvider.GetRequiredService<MemoryContext>();
            context.Add(note);
            await context.SaveChangesAsync();

            Assert.Empty(context.ChangeTracker.Entries<MemoryLine>());
            var log = await context.Set<Log>().SingleAsync(l => l.EntityId == note.Id.ToString());
            Assert.Equal((typeof(MemoryOrder).FullName, order.Id.ToString()), (log.RootEntityType, log.RootEntityId));
        }
    }

    private sealed class MemoryOrder : IEntity
    {
        public Guid Id { get; set; } = Guid.NewGuid();
    }

    private sealed class MemoryLine : IEntity
    {
        public Guid Id { get; set; } = Guid.NewGuid();
        [Parent] public Guid OrderId { get; set; }
    }

    private sealed class MemoryNote : IEntity
    {
        public Guid Id { get; set; } = Guid.NewGuid();
        [Parent] public Guid LineId { get; set; }
    }

    private sealed class MemoryContext(DbContextOptions<MemoryContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<MemoryOrder>();
            modelBuilder.Entity<MemoryLine>().HasOne<MemoryOrder>().WithMany().HasForeignKey(l => l.OrderId);
            modelBuilder.Entity<MemoryNote>().HasOne<MemoryLine>().WithMany().HasForeignKey(n => n.LineId);
            modelBuilder.AddEntityHistory();
        }
    }
}
