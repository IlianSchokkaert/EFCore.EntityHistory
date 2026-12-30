using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace EFCore.EntityHistory.Tests;

/// <summary>Whose history a log is part of.</summary>
public class RootEntityTests(Database database) : DatabaseTest(database)
{
    [Fact]
    public async Task An_entity_without_parent_field_is_its_own_root()
    {
        var order = new Order();
        await SeedAsync(order);

        await AssertRootAsync(order.Id, "Order", order.Id);
    }

    [Fact]
    public async Task New_children_and_grandchildren_get_the_top_entity()
    {
        var order = new Order { Lines = [new OrderLine(), new OrderLine()] };
        var other = new Order { Lines = [new OrderLine()] };
        var note = new LineNote { OrderLineId = order.Lines[0].Id };
        await SeedAsync(order, other, note);

        await AssertRootAsync(order.Lines[0].Id, "Order", order.Id);
        await AssertRootAsync(order.Lines[1].Id, "Order", order.Id);
        await AssertRootAsync(note.Id, "Order", order.Id);
        await AssertRootAsync(other.Lines[0].Id, "Order", other.Id);
    }

    [Theory, InlineData(true), InlineData(false)]
    public async Task A_parent_that_is_not_loaded_is_looked_up_and_stays_untracked(bool async)
    {
        var order = new Order { Lines = [new OrderLine()] };
        await SeedAsync(order);
        await using var work = NewWork();
        var notes = new[] { new LineNote { OrderLineId = order.Lines[0].Id }, new LineNote { OrderLineId = order.Lines[0].Id } };
        work.Db.AddRange(notes);
        Database.Commands.Reads.Clear();
        await work.SaveAsync(async);

        Assert.Single(Database.Commands.Reads, sql => sql.Contains("FROM [OrderLine]")); // once for both notes
        Assert.Empty(work.Db.ChangeTracker.Entries<OrderLine>());
        await AssertRootAsync(notes[0].Id, "Order", order.Id);
        await AssertRootAsync(notes[1].Id, "Order", order.Id);
    }

    [Fact]
    public async Task A_parent_without_a_parent_field_is_not_looked_up()
    {
        var order = new Order();
        await SeedAsync(order);
        await using var work = NewWork();
        var line = new OrderLine { OrderId = order.Id };
        work.Db.Add(line);
        Database.Commands.Reads.Clear();
        await work.SaveAsync();

        Assert.DoesNotContain(Database.Commands.Reads, sql => sql.Contains("FROM [Orders]"));
        await AssertRootAsync(line.Id, "Order", order.Id);
    }

    [Fact]
    public async Task A_child_moved_to_another_parent_gets_the_new_root()
    {
        var from = new Order { Lines = [new OrderLine()] };
        var to = new Order();
        await SeedAsync(from, to);
        await using var work = NewWork();
        var line = await work.Db.Set<OrderLine>().SingleAsync(l => l.OrderId == from.Id);
        line.OrderId = to.Id;
        await work.SaveAsync();

        await AssertRootAsync(line.Id, "Order", to.Id);
    }

    [Fact]
    public async Task A_child_taken_out_of_the_list_of_its_parent_keeps_its_root()
    {
        var order = new Order { Lines = [new OrderLine()] };
        await SeedAsync(order);
        await using var work = NewWork();
        var loaded = await work.Db.Orders.Include(o => o.Lines).SingleAsync(o => o.Id == order.Id);
        loaded.Lines.Clear();
        await work.SaveAsync();

        Assert.Equal(ChangeType.Delete, (await LastLogOfAsync(order.Lines[0].Id)).ChangeType);
        await AssertRootAsync(order.Lines[0].Id, "Order", order.Id);
    }

    [Fact]
    public async Task Removing_a_whole_branch_keeps_the_root()
    {
        var order = new Order { Lines = [new OrderLine()] };
        var note = new LineNote { OrderLineId = order.Lines[0].Id };
        await SeedAsync(order, note);
        await using var work = NewWork();
        work.Db.Remove(await work.Db.Set<LineNote>().SingleAsync(n => n.Id == note.Id));
        work.Db.Remove(await work.Db.Set<OrderLine>().SingleAsync(l => l.OrderId == order.Id));
        await work.SaveAsync();

        await AssertRootAsync(note.Id, "Order", order.Id);
    }

    [Fact]
    public async Task An_empty_parent_field_ends_the_search()
    {
        var top = new Category();
        var middle = new Category { ParentId = top.Id };
        var bottom = new Category { ParentId = middle.Id };
        await SeedAsync(top, middle, bottom);

        await AssertRootAsync(top.Id, "Category", top.Id);
        await AssertRootAsync(bottom.Id, "Category", top.Id);
    }

    [Fact]
    public async Task In_a_circle_of_parents_the_last_one_not_taken_before_is_the_root()
    {
        var a = new Category();
        var b = new Category { ParentId = a.Id };
        await using var work = NewWork();
        await work.AddAsync(a, b);
        a.ParentId = b.Id;
        await work.SaveAsync().WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(2, (await LogsOfAsync(a.Id)).Count);
        await AssertRootAsync(a.Id, "Category", b.Id);
    }

    [Fact]
    public async Task A_parent_can_be_a_class_that_is_not_logged()
    {
        var country = new Country { Name = "Belgium" };
        await SeedAsync(country);
        var city = new City { CountryId = country.Id };
        await SeedAsync(city);

        var log = await LastLogOfAsync(city.Id);
        Assert.Equal((typeof(Country).FullName, country.Id.ToString()), (log.RootEntityType, log.RootEntityId));
    }

    [Fact]
    public async Task A_parent_can_have_0_as_its_ID()
    {
        await using var work = NewWork();
        await work.Db.Database.ExecuteSqlRawAsync(
            "SET IDENTITY_INSERT Country ON; INSERT Country (Id, Name) VALUES (0, 'Zero'); SET IDENTITY_INSERT Country OFF");
        var city = new City { CountryId = 0 };
        await work.AddAsync(city);

        var log = await LastLogOfAsync(city.Id);
        Assert.Equal((typeof(Country).FullName, "0"), (log.RootEntityType, log.RootEntityId));
    }

    [Fact]
    public async Task An_empty_GUID_in_a_parent_field_is_no_parent()
    {
        var category = new Category();
        await SeedAsync(category);
        await using var work = NewWork();
        var loaded = await work.Db.Set<Category>().SingleAsync(c => c.Id == category.Id);
        await work.Db.Database.ExecuteSqlRawAsync("ALTER TABLE Category NOCHECK CONSTRAINT ALL");
        loaded.ParentId = Guid.Empty;
        await work.SaveAsync();
        loaded.ParentId = null;
        await work.SaveAsync();
        await work.Db.Database.ExecuteSqlRawAsync("ALTER TABLE Category CHECK CONSTRAINT ALL");

        Assert.All(await LogsOfAsync(category.Id), log => Assert.Equal(category.Id.ToString(), log.RootEntityId));
    }

    [Fact]
    public async Task A_new_parent_whose_ID_is_made_by_the_database_is_refused()
    {
        await using var work = NewWork();
        work.Db.Add(new City { Country = new Country { Name = "Belgium" } });

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => work.SaveAsync());
        Assert.Contains("Country.Id", error.Message);
    }

    [Fact]
    public async Task With_inheritance_the_root_is_the_concrete_class()
    {
        var item = new SetItem();
        await SeedAsync(item);
        var photo = new ItemPhoto { ShopItemId = item.Id };
        await SeedAsync(photo);

        await AssertRootAsync(photo.Id, "SetItem", item.Id);
    }

    [Fact]
    public async Task The_subject_is_the_root_only_of_entities_without_a_parent_field()
    {
        var order = new Order { Lines = [new OrderLine()] };
        var category = new Category();
        var card = new GiftCard();
        var subject = Guid.NewGuid();
        await using var work = NewWork();
        work.Unit.Subject = EntityReference.To<Order>(subject);
        await work.AddAsync(card, category, order);

        await AssertRootAsync(card.Id, "Order", subject);
        await AssertRootAsync(category.Id, "Category", category.Id);
        await AssertRootAsync(order.Lines[0].Id, "Order", order.Id);
    }

    [Fact]
    public async Task Changes_are_not_searched_again_for_each_log()
    {
        Assert.Equal(await ScansAsync(2), await ScansAsync(30));

        async Task<int> ScansAsync(int lines)
        {
            await using var work = NewWork();
            var scans = 0;
            work.Db.ChangeTracker.DetectingAllChanges += (_, _) => scans++;
            work.Db.Add(new Order { Lines = [.. Enumerable.Range(0, lines).Select(_ => new OrderLine())] });
            await work.SaveAsync();
            return scans;
        }
    }

    private async Task AssertRootAsync(Guid entity, string type, Guid root)
    {
        var log = await LastLogOfAsync(entity);
        Assert.Equal(($"EFCore.EntityHistory.Tests.{type}", root.ToString()), (log.RootEntityType, log.RootEntityId));
    }

    [Fact]
    public async Task A_parent_field_that_is_no_foreign_key_is_refused()
    {
        await using var services = new ServiceCollection()
            .AddDbContext<LooseContext>(o => o.UseSqlServer(Database.ConnectionString))
            .AddEntityHistory<LooseContext>()
            .BuildServiceProvider();
        await using var scope = services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<LooseContext>();
        context.Add(new Loose { SomethingId = Guid.NewGuid() });

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => context.SaveChangesAsync());
        Assert.Contains("Loose.SomethingId", error.Message);
    }

    [Theory, InlineData(true), InlineData(false)]
    public async Task A_parent_field_that_is_no_foreign_key_is_refused_at_the_save_of_any_entity(bool async)
    {
        await using var services = new ServiceCollection()
            .AddDbContext<LooseContext>(o => o.UseSqlServer(Database.ConnectionString))
            .AddEntityHistory<LooseContext>()
            .BuildServiceProvider();
        await using var scope = services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<LooseContext>();
        context.Add(new GiftCard()); // nothing wrong with this one

        var first = await Assert.ThrowsAsync<InvalidOperationException>(() => SaveAsync());
        Assert.Contains("Loose.SomethingId", first.Message);

        // Not only the first time.
        var second = await Assert.ThrowsAsync<InvalidOperationException>(() => SaveAsync());
        Assert.Equal(first.Message, second.Message);

        async Task SaveAsync() => _ = async ? await context.SaveChangesAsync() : context.SaveChanges();
    }

    [Fact]
    public async Task All_parent_fields_that_are_no_foreign_key_are_named_in_one_message()
    {
        await using var services = new ServiceCollection()
            .AddDbContext<LooseContext>(o => o.UseSqlServer(Database.ConnectionString))
            .AddEntityHistory<LooseContext>()
            .BuildServiceProvider();
        await using var scope = services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<LooseContext>();
        context.Add(new GiftCard());

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => context.SaveChangesAsync());
        Assert.Contains("Loose.SomethingId", error.Message);
        Assert.Contains("Looser.OtherId", error.Message);
        Assert.DoesNotContain("Category", error.Message); // that one has its foreign key
    }

    [Fact]
    public async Task A_parent_field_on_a_class_marked_as_not_logged_stops_no_save_of_another_class()
    {
        await using var context = NewUnloggedContext();
        var card = new GiftCard();
        context.Add(card);
        await context.SaveChangesAsync();

        var log = Assert.Single(await context.Set<Log>().ToListAsync());
        Assert.Equal(card.Id.ToString(), log.EntityId);
    }

    [Fact]
    public async Task A_parent_field_on_a_class_marked_as_not_logged_stops_no_save_of_that_class()
    {
        await using var context = NewUnloggedContext();
        context.Add(new UnloggedLoose { SomethingId = Guid.NewGuid() });
        await context.SaveChangesAsync();

        Assert.Equal(1, await context.Set<UnloggedLoose>().CountAsync());
        Assert.Empty(await context.Set<Log>().ToListAsync());
    }

    [Fact]
    public async Task A_parent_field_on_a_class_without_IEntity_stops_no_save()
    {
        var options = new DbContextOptionsBuilder<PlainContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .UseEntityHistory(new UnitOfWork())
            .Options;
        await using var context = new PlainContext(options);
        var card = new GiftCard();
        context.AddRange(card, new PlainLoose { SomethingId = Guid.NewGuid() });
        await context.SaveChangesAsync();

        var log = Assert.Single(await context.Set<Log>().ToListAsync());
        Assert.Equal(card.Id.ToString(), log.EntityId);
    }

    [Fact]
    public async Task A_parent_field_on_a_class_that_is_not_logged_is_still_refused_when_a_logged_class_has_that_class_as_parent()
    {
        var options = new DbContextOptionsBuilder<ChainContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .UseEntityHistory(new UnitOfWork())
            .Options;
        await using var context = new ChainContext(options);
        context.Add(new GiftCard());

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => context.SaveChangesAsync());
        Assert.Contains("PlainLoose.SomethingId", error.Message);
    }

    private static UnloggedContext NewUnloggedContext() => new(
        new DbContextOptionsBuilder<UnloggedContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .UseEntityHistory(new UnitOfWork())
            .Options);

    [NotLogged]
    private sealed class UnloggedLoose : IEntity
    {
        public Guid Id { get; set; } = Guid.NewGuid();
        [Parent] public Guid SomethingId { get; set; }
    }

    private sealed class PlainLoose
    {
        public Guid Id { get; set; } = Guid.NewGuid();
        [Parent] public Guid SomethingId { get; set; }
    }

    private sealed class PlainChild : IEntity
    {
        public Guid Id { get; set; } = Guid.NewGuid();
        [Parent] public Guid PlainLooseId { get; set; }
    }

    private sealed class UnloggedContext(DbContextOptions<UnloggedContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<UnloggedLoose>();
            modelBuilder.Entity<GiftCard>();
            modelBuilder.AddEntityHistory();
        }
    }

    private sealed class PlainContext(DbContextOptions<PlainContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<PlainLoose>();
            modelBuilder.Entity<GiftCard>();
            modelBuilder.AddEntityHistory();
        }
    }

    private sealed class ChainContext(DbContextOptions<ChainContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<PlainLoose>();
            modelBuilder.Entity<PlainChild>().HasOne<PlainLoose>().WithMany().HasForeignKey(c => c.PlainLooseId);
            modelBuilder.Entity<GiftCard>();
            modelBuilder.AddEntityHistory();
        }
    }

    private sealed class Loose : IEntity
    {
        public Guid Id { get; set; } = Guid.NewGuid();
        [Parent] public Guid SomethingId { get; set; }
    }

    private sealed class Looser : IEntity
    {
        public Guid Id { get; set; } = Guid.NewGuid();
        [Parent] public Guid OtherId { get; set; }
    }

    private sealed class LooseContext(DbContextOptions<LooseContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Loose>();
            modelBuilder.Entity<Looser>();
            modelBuilder.Entity<GiftCard>().Property(g => g.Balance).HasPrecision(18, 2);
            modelBuilder.Entity<Category>().HasOne<Category>().WithMany().HasForeignKey(c => c.ParentId);
            modelBuilder.AddEntityHistory();
        }
    }
}
