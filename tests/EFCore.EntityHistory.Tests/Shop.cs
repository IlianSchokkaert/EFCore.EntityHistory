using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;

namespace EFCore.EntityHistory.Tests;

public enum OrderStatus { Booked, Sent }

public class Address
{
    public required string City { get; set; }
    [NotLogged] public string? Street { get; set; }
}

public class Order : IEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string? Comment { get; set; }
    public decimal Total { get; set; }
    public OrderStatus Status { get; set; }
    [NotLogged] public string? Phone { get; set; }
    public byte[]? Photo { get; set; }
    public List<string> Tags { get; set; } = [];
    public Address Address { get; set; } = new() { City = "Ghent" };
    public Address? BillingAddress { get; set; }
    public DateTime CreatedAt { get; set; }
    public decimal TotalWithTax { get; set; } // computed by the database
    [DeletionMark] public bool IsDeleted { get; set; }
    [Timestamp] public byte[]? Version { get; set; }
    public virtual List<OrderLine> Lines { get; set; } = [];
}

public class OrderLine : IEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    [Parent] public Guid OrderId { get; set; }
    public int Quantity { get; set; }
}

public class LineNote : IEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    [Parent] public Guid OrderLineId { get; set; }
    public string Text { get; set; } = "note";
}

public class GiftCard : IEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public decimal Balance { get; set; }

    // Not named by the application as a deletion mark, so it is an ordinary field.
    public bool IsDeleted { get; set; }
}

public class CartItem : IEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public int Quantity { get; set; }
}

[NotLogged]
public class Session : IEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string? Data { get; set; }
}

public class Country
{
    public int Id { get; set; }
    public required string Name { get; set; }
}

public class City : IEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    [Parent] public int CountryId { get; set; }
    public virtual Country? Country { get; set; }
}

public class Category : IEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    [Parent] public Guid? ParentId { get; set; }
    public string? Name { get; set; }
}

public abstract class ShopItem : IEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();
}

public class SetItem : ShopItem;

public class ItemPhoto : IEntity
{
    public Guid Id { get; set; } = Guid.NewGuid();
    [Parent] public Guid ShopItemId { get; set; }
}

public class DatabaseMade : IEntity
{
    public Guid Id { get; set; }
}

public class ShopContext(DbContextOptions<ShopContext> options) : DbContext(options)
{
    public DbSet<Order> Orders => Set<Order>();
    public DbSet<Log> Logs => Set<Log>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        AddShop(modelBuilder);
        modelBuilder.AddEntityHistory();
    }

    /// <summary>The shop without the logs, for contexts that map the logs in their own way onto the same database.</summary>
    public static void AddShop(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Order>(order =>
        {
            order.ToTable("Orders"); // as the DbSet of ShopContext names it
            order.Property(o => o.Total).HasPrecision(18, 2);
            order.Property(o => o.Status).HasConversion<string>();
            order.Property(o => o.CreatedAt).HasDefaultValueSql("GETUTCDATE()");
            order.Property(o => o.TotalWithTax).HasPrecision(18, 2).HasComputedColumnSql("CAST([Total] * 1.21 AS decimal(18, 2))");
            order.ComplexProperty(o => o.Address);
            order.ComplexProperty(o => o.BillingAddress);
            order.HasQueryFilter(o => !o.IsDeleted);
        });
        modelBuilder.Entity<LineNote>().HasOne<OrderLine>().WithMany().HasForeignKey(n => n.OrderLineId);
        modelBuilder.Entity<GiftCard>().Property(g => g.Balance).HasPrecision(18, 2);
        modelBuilder.Entity<CartItem>();
        modelBuilder.Entity<Session>();
        modelBuilder.Entity<City>();
        modelBuilder.Entity<Category>().HasOne<Category>().WithMany().HasForeignKey(c => c.ParentId);
        modelBuilder.Entity<ShopItem>();
        modelBuilder.Entity<SetItem>();
        modelBuilder.Entity<ItemPhoto>().HasOne<ShopItem>().WithMany().HasForeignKey(p => p.ShopItemId);
        modelBuilder.Entity<DatabaseMade>().Property(d => d.Id).HasDefaultValueSql("NEWID()");
    }
}
