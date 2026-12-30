using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Microsoft.Extensions.DependencyInjection;

namespace EFCore.EntityHistory.Tests;

/// <summary>How an application changes the way the logs are kept.</summary>
public class MappingTests(Database database) : DatabaseTest(database)
{
    [Fact]
    public async Task The_logs_can_be_mapped_onto_an_existing_table_with_other_names_and_types()
    {
        await using var services = new ServiceCollection()
            .AddDbContext<RemappedContext>(o => o.UseSqlServer(Database.ConnectionString))
            .AddEntityHistory<RemappedContext>()
            .BuildServiceProvider(validateScopes: true);
        await using var scope = services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<RemappedContext>();
        await context.Database.ExecuteSqlRawAsync(
            """
            IF OBJECT_ID('AuditTrail') IS NULL
                CREATE TABLE AuditTrail (
                    AuditId uniqueidentifier NOT NULL PRIMARY KEY,
                    Kind nvarchar(400) NOT NULL,
                    [Key] uniqueidentifier NOT NULL,
                    RootKind nvarchar(400) NOT NULL,
                    RootKey uniqueidentifier NOT NULL,
                    [Action] int NOT NULL,
                    Payload nvarchar(max) NOT NULL,
                    [At] datetime2 NOT NULL,
                    [By] nvarchar(100) NOT NULL,
                    Batch uniqueidentifier NOT NULL)
            """);

        var order = new Order { Lines = [new OrderLine()] };
        context.Add(order);
        await context.SaveChangesAsync();

        var page = await context.GetLogsAsync(DateTime.UtcNow, 1, 10, EntityReference.To<Order>(order.Id));
        Assert.Equal(
            new[] { order.Id.ToString(), order.Lines[0].Id.ToString() }.Order(),
            page.Logs.Select(l => l.EntityId).Order());
        Assert.All(page.Logs, log => Assert.Equal(ChangeType.Create, log.ChangeType));

        var rows = await context.Database
            .SqlQuery<AuditRow>($"SELECT [Key] AS EntityKey, [Action] AS ChangeNumber FROM AuditTrail WHERE RootKey = {order.Id}")
            .ToListAsync();
        Assert.Equal(new[] { order.Id, order.Lines[0].Id }.Order(), rows.Select(r => r.EntityKey).Order());
        Assert.All(rows, row => Assert.Equal(1, row.ChangeNumber));

        Assert.Empty(await LogsOfAsync(order.Id)); // nothing went to the table of the library
    }

    [Fact]
    public async Task Rows_of_an_existing_table_without_actor_and_root_are_read_and_new_rows_get_them()
    {
        await using var services = new ServiceCollection()
            .AddDbContext<OlderRowsContext>(o => o.UseSqlServer(Database.ConnectionString))
            .AddEntityHistory<OlderRowsContext>()
            .BuildServiceProvider(validateScopes: true);
        await using var scope = services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<OlderRowsContext>();
        var old = Guid.NewGuid();
        await context.Database.ExecuteSqlAsync(
            $"""
            IF OBJECT_ID('OlderTrail') IS NULL
                CREATE TABLE OlderTrail (
                    Id uniqueidentifier NOT NULL PRIMARY KEY,
                    EntityType nvarchar(400) NOT NULL,
                    EntityId nvarchar(450) NOT NULL,
                    RootKind nvarchar(400) NULL,
                    RootKey uniqueidentifier NULL,
                    ChangeType nvarchar(10) NOT NULL,
                    Change nvarchar(max) NOT NULL,
                    [Timestamp] datetime2 NOT NULL,
                    [By] nvarchar(100) NULL,
                    UnitOfWorkId uniqueidentifier NOT NULL);
            INSERT OlderTrail (Id, EntityType, EntityId, RootKind, RootKey, ChangeType, Change, [Timestamp], [By], UnitOfWorkId)
            VALUES (NEWID(), 'Shop.Old', {old.ToString()}, NULL, NULL, 'Create', '{"{}"}', '2020-01-01', NULL, NEWID())
            """);

        var page = await context.GetLogsAsync(DateTime.UtcNow, 1, 10, new EntityReference("Shop.Old", old.ToString()));
        var older = Assert.Single(page.Logs);
        Assert.Equal((null, null, null), (older.Actor, older.RootEntityType, older.RootEntityId));

        var card = new GiftCard();
        context.Add(card);
        await context.SaveChangesAsync();

        var row = await context.Database
            .SqlQuery<string?>($"SELECT [By] + '/' + RootKind + '/' + CAST(RootKey AS nvarchar(36)) AS Value FROM OlderTrail WHERE EntityId = {card.Id.ToString()}")
            .SingleAsync();
        Assert.Equal($"Anonymous/{typeof(GiftCard).FullName}/{card.Id}", row, ignoreCase: true);
    }

    [Fact]
    public async Task Type_names_can_be_kept_without_their_namespace()
    {
        await using var services = new ServiceCollection()
            .AddDbContext<ShortNamesContext>(o => o.UseSqlServer(Database.ConnectionString))
            .AddEntityHistory<ShortNamesContext>()
            .BuildServiceProvider(validateScopes: true);
        await using var scope = services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<ShortNamesContext>();

        var order = new Order { Lines = [new OrderLine()] };
        var card = new GiftCard();
        context.Add(order);
        await context.SaveChangesAsync();
        scope.ServiceProvider.GetRequiredService<UnitOfWork>().Subject = EntityReference.To<Order>(order.Id);
        context.Add(card);
        await context.SaveChangesAsync();

        var page = await context.GetLogsAsync(DateTime.UtcNow, 1, 10, EntityReference.To<Order>(order.Id));
        Assert.Equal(["GiftCard", "Order", "OrderLine"], page.Logs.Select(l => l.EntityType).Order());
        Assert.All(page.Logs, log => Assert.Equal("Order", log.RootEntityType));

        var kept = await context.Database
            .SqlQuery<string>($"SELECT EntityType + '/' + RootEntityType AS Value FROM EntityHistoryLogs WHERE RootEntityId = {order.Id.ToString()}")
            .ToListAsync();
        Assert.Equal(["GiftCard/Order", "Order/Order", "OrderLine/Order"], kept.Order());
    }

    [Theory]
    [InlineData("Shop.Sales.Order", "Order")]
    [InlineData("Order", "Order")]
    [InlineData("Shop.Outer+Inner", "Outer+Inner")]
    [InlineData("Shop.Box`1[Shop.Sales.Order]", "Box`1[Shop.Sales.Order]")]
    public void Only_the_namespace_of_the_class_itself_is_left_out(string name, string expected)
    {
        Assert.Equal(expected, EntityReference.WithoutNamespace(name));
    }

    [Fact]
    public async Task The_conversion_of_the_timestamp_to_UTC_can_be_taken_off()
    {
        await using var services = new ServiceCollection()
            .AddDbContext<PlainTimestampContext>(o => o.UseSqlServer(Database.ConnectionString))
            .AddEntityHistory<PlainTimestampContext>()
            .BuildServiceProvider(validateScopes: true);
        await using var scope = services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<PlainTimestampContext>();
        var card = new GiftCard();
        context.Add(card);
        await context.SaveChangesAsync();

        var log = await context.Set<Log>().AsNoTracking().SingleAsync(l => l.EntityId == card.Id.ToString());
        Assert.Equal(DateTimeKind.Unspecified, log.Timestamp.Kind);
        Assert.Equal(DateTimeKind.Utc, (await LastLogOfAsync(card.Id)).Timestamp.Kind); // the same row, read as the library maps it
    }

    private sealed class PlainTimestampContext(DbContextOptions<PlainTimestampContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            ShopContext.AddShop(modelBuilder);
            modelBuilder.AddEntityHistory();
            modelBuilder.Entity<Log>().Property(l => l.Timestamp).HasConversion((ValueConverter?)null);
        }
    }

    private sealed class ShortNamesContext(DbContextOptions<ShortNamesContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            ShopContext.AddShop(modelBuilder);
            modelBuilder.AddEntityHistory(EntityTypeNames.WithoutNamespace);
        }
    }

    private sealed class OlderRowsContext(DbContextOptions<OlderRowsContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            ShopContext.AddShop(modelBuilder);
            modelBuilder.AddEntityHistory();
            modelBuilder.Entity<Log>(log =>
            {
                log.ToTable("OlderTrail");
                log.Property(l => l.RootEntityType).HasColumnName("RootKind").IsRequired(false);
                log.Property(l => l.RootEntityId).HasColumnName("RootKey").HasConversion<Guid>().IsRequired(false);
                log.Property(l => l.Actor).HasColumnName("By").IsRequired(false);
            });
        }
    }

    private sealed class AuditRow
    {
        public Guid EntityKey { get; set; }
        public int ChangeNumber { get; set; }
    }

    private sealed class RemappedContext(DbContextOptions<RemappedContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            ShopContext.AddShop(modelBuilder);
            modelBuilder.AddEntityHistory();
            modelBuilder.Entity<Log>(log =>
            {
                log.ToTable("AuditTrail");
                log.Property(l => l.Id).HasColumnName("AuditId");
                log.Property(l => l.EntityType).HasColumnName("Kind");
                log.Property(l => l.EntityId).HasColumnName("Key").HasConversion<Guid>();
                log.Property(l => l.RootEntityType).HasColumnName("RootKind");
                log.Property(l => l.RootEntityId).HasColumnName("RootKey").HasConversion<Guid>();
                log.Property(l => l.ChangeType).HasColumnName("Action").HasConversion<int>();
                log.Property(l => l.Change).HasColumnName("Payload");
                log.Property(l => l.Timestamp).HasColumnName("At");
                log.Property(l => l.Actor).HasColumnName("By");
                log.Property(l => l.UnitOfWorkId).HasColumnName("Batch");
            });
        }
    }
}
