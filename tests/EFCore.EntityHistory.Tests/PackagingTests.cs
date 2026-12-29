using EFCore.EntityHistory.Tests.Domain;
using Microsoft.EntityFrameworkCore;

namespace EFCore.EntityHistory.Tests;

/// <summary>What is in which package.</summary>
public class PackagingTests
{
    [Theory]
    [InlineData(typeof(IEntity))]
    [InlineData(typeof(ParentAttribute))]
    [InlineData(typeof(NotLoggedAttribute))]
    [InlineData(typeof(DeletionMarkAttribute))]
    public void What_an_entity_class_needs_comes_without_Entity_Framework(Type type)
    {
        Assert.DoesNotContain(
            type.Assembly.GetReferencedAssemblies(),
            assembly => assembly.Name!.StartsWith("Microsoft.EntityFrameworkCore"));
    }

    [Fact]
    public async Task Entities_of_a_project_with_only_the_abstractions_are_logged()
    {
        Assert.Equal(
            ["EFCore.EntityHistory.Abstractions"],
            typeof(Product).Assembly.GetReferencedAssemblies().Select(a => a.Name!).Where(name => !name.StartsWith("System.")));

        var options = new DbContextOptionsBuilder<ProductContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .UseEntityHistory(new UnitOfWork())
            .Options;
        await using var context = new ProductContext(options);
        var product = new Product { Name = "Brick", Supplier = "secret" };
        var part = new ProductPart { ProductId = product.Id };
        context.AddRange(product, part);
        await context.SaveChangesAsync();
        product.IsDeleted = true;
        await context.SaveChangesAsync();

        var logs = await context.Set<Log>().OrderBy(l => l.Timestamp).ToListAsync();
        Assert.Equal(3, logs.Count);
        Assert.All(logs, log =>
            Assert.Equal((typeof(Product).FullName, product.Id.ToString()), (log.RootEntityType, log.RootEntityId)));
        Assert.Equal(ChangeType.Delete, logs[2].ChangeType);
        Assert.DoesNotContain(logs, log => log.Change.Contains("secret"));
    }

    private sealed class ProductContext(DbContextOptions<ProductContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Product>();
            modelBuilder.Entity<ProductPart>().HasOne<Product>().WithMany().HasForeignKey(p => p.ProductId);
            modelBuilder.AddEntityHistory();
        }
    }
}
