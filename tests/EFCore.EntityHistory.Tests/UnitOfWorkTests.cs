using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace EFCore.EntityHistory.Tests;

public class UnitOfWorkTests(Database database) : DatabaseTest(database)
{
    [Fact]
    public async Task A_new_unit_of_work_is_Anonymous_and_not_paused()
    {
        var card = new GiftCard();
        await using var work = NewWork();
        Assert.False(work.Unit.LoggingPaused);
        Assert.Null(work.Unit.Subject);
        await work.AddAsync(card);

        Assert.Equal("Anonymous", (await LastLogOfAsync(card.Id)).Actor);
    }

    [Fact]
    public async Task The_named_actor_is_in_the_log()
    {
        var card = new GiftCard();
        await using var work = NewWork();
        work.Unit.Actor = "Ann";
        await work.AddAsync(card);

        Assert.Equal("Ann", (await LastLogOfAsync(card.Id)).Actor);
    }

    [Fact]
    public async Task The_actor_can_come_from_the_registration()
    {
        await using var services = ServicesWithActor(_ => "Ann");
        await using var scope = services.CreateAsyncScope();
        var card = new GiftCard();
        var context = scope.ServiceProvider.GetRequiredService<ShopContext>();
        context.Add(card);
        await context.SaveChangesAsync();

        Assert.Equal("Ann", (await LastLogOfAsync(card.Id)).Actor);
    }

    [Fact]
    public async Task An_actor_that_is_set_wins_from_the_one_of_the_registration()
    {
        await using var services = ServicesWithActor(_ => "Ann");
        await using var scope = services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<UnitOfWork>().Actor = "Bob";
        var card = new GiftCard();
        var context = scope.ServiceProvider.GetRequiredService<ShopContext>();
        context.Add(card);
        await context.SaveChangesAsync();

        Assert.Equal("Bob", (await LastLogOfAsync(card.Id)).Actor);
    }

    [Fact]
    public async Task The_actor_of_the_registration_is_asked_at_each_save_from_the_services_of_the_scope()
    {
        await using var services = ServicesWithActor(scope => scope.GetRequiredService<CurrentUser>().Name);
        await using var scope = services.CreateAsyncScope();
        var user = scope.ServiceProvider.GetRequiredService<CurrentUser>();
        var context = scope.ServiceProvider.GetRequiredService<ShopContext>();
        GiftCard first = new(), second = new(), third = new();

        context.Add(first);
        await context.SaveChangesAsync(); // nobody yet
        user.Name = "Ann";
        context.Add(second);
        await context.SaveChangesAsync();
        user.Name = "Bob";
        context.Add(third);
        context.SaveChanges();

        Assert.Equal("Anonymous", (await LastLogOfAsync(first.Id)).Actor);
        Assert.Equal("Ann", (await LastLogOfAsync(second.Id)).Actor);
        Assert.Equal("Bob", (await LastLogOfAsync(third.Id)).Actor);
    }

    private sealed class CurrentUser
    {
        public string? Name { get; set; }
    }

    private ServiceProvider ServicesWithActor(Func<IServiceProvider, string?> actor) =>
        new ServiceCollection()
            .AddScoped<CurrentUser>()
            .AddDbContext<ShopContext>(o => o.UseSqlServer(Database.ConnectionString))
            .AddEntityHistory<ShopContext>(options => options.Actor = actor)
            .BuildServiceProvider(validateScopes: true);

    [Fact]
    public async Task A_context_made_with_new_gives_the_unit_of_work_of_its_options()
    {
        var unitOfWork = new UnitOfWork();
        var options = new DbContextOptionsBuilder<ShopContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .UseEntityHistory(unitOfWork)
            .Options;
        await using var context = new ShopContext(options);

        Assert.Same(unitOfWork, context.GetUnitOfWork());
    }

    [Fact]
    public async Task A_context_of_a_scope_gives_the_unit_of_work_of_that_scope()
    {
        await using var work = NewWork();
        await using var other = NewWork();

        Assert.Same(work.Unit, work.Db.GetUnitOfWork());
        Assert.Same(other.Unit, other.Db.GetUnitOfWork());
        Assert.NotSame(work.Unit, other.Unit);
    }

    [Fact]
    public async Task A_context_that_is_not_logged_has_no_unit_of_work_to_give()
    {
        var options = new DbContextOptionsBuilder<ShopContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var context = new ShopContext(options);

        var error = Assert.Throws<InvalidOperationException>(() => context.GetUnitOfWork());
        Assert.Contains("ShopContext", error.Message);
        Assert.Contains("AddEntityHistory", error.Message);
    }

    [Fact]
    public async Task A_context_that_is_not_logged_can_be_asked_for_its_unit_of_work_without_an_error()
    {
        var options = new DbContextOptionsBuilder<ShopContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var context = new ShopContext(options);

        Assert.Null(context.FindUnitOfWork());
        Assert.Throws<InvalidOperationException>(() => context.GetUnitOfWork()); // that one keeps refusing
    }

    [Fact]
    public async Task A_logged_context_that_is_asked_without_an_error_gives_its_unit_of_work()
    {
        var unitOfWork = new UnitOfWork();
        var options = new DbContextOptionsBuilder<ShopContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .UseEntityHistory(unitOfWork)
            .Options;
        await using var context = new ShopContext(options);
        await using var work = NewWork();

        Assert.Same(unitOfWork, context.FindUnitOfWork());
        Assert.Same(work.Unit, work.Db.FindUnitOfWork());
    }

    [Fact]
    public async Task All_saves_of_a_scope_share_a_unit_of_work_and_scopes_do_not()
    {
        GiftCard first = new(), second = new(), other = new();
        await using var work = NewWork();
        await work.AddAsync(first);
        await work.AddAsync(second);
        await SeedAsync(other);

        Assert.Equal(work.Unit.Id, (await LastLogOfAsync(first.Id)).UnitOfWorkId);
        Assert.Equal(work.Unit.Id, (await LastLogOfAsync(second.Id)).UnitOfWorkId);
        Assert.NotEqual(work.Unit.Id, (await LastLogOfAsync(other.Id)).UnitOfWorkId);
    }

    [Fact]
    public async Task Paused_saves_are_not_logged_and_the_state_before_comes_back()
    {
        GiftCard paused = new(), nested = new(), after = new();
        await using var work = NewWork();
        using (work.Unit.PauseLogging("import"))
        {
            await work.AddAsync(paused);
            using (work.Unit.PauseLogging("inner"))
            {
                Assert.Equal("inner", work.Unit.PauseReason);
            }

            Assert.True(work.Unit.LoggingPaused);
            Assert.Equal("import", work.Unit.PauseReason);
            await work.AddAsync(nested);
        }

        Assert.False(work.Unit.LoggingPaused);
        Assert.Null(work.Unit.PauseReason);
        await work.AddAsync(after);

        Assert.Empty(await LogsOfAsync(paused.Id));
        Assert.Empty(await LogsOfAsync(nested.Id));
        Assert.Single(await LogsOfAsync(after.Id));
    }

    [Theory, InlineData(true), InlineData(false)]
    public async Task A_pause_for_one_class_leaves_the_rest_of_the_save_logged(bool async)
    {
        var order = new Order();
        var item = new CartItem();
        await SeedAsync(order, item);
        await using var work = NewWork();
        work.Db.Remove(await work.Db.Set<CartItem>().SingleAsync(i => i.Id == item.Id));
        (await work.Db.Orders.SingleAsync(o => o.Id == order.Id)).Comment = "paid";

        using (work.Unit.PauseLogging<CartItem>("a cart is no history"))
        {
            Assert.False(work.Unit.LoggingPaused); // that is the pause of everything
            await work.SaveAsync(async);
        }

        Assert.False(await work.Db.Set<CartItem>().AnyAsync(i => i.Id == item.Id));
        Assert.Equal(ChangeType.Create, Assert.Single(await LogsOfAsync(item.Id)).ChangeType);
        Assert.Equal([ChangeType.Create, ChangeType.Update], (await LogsOfAsync(order.Id)).Select(l => l.ChangeType));
    }

    [Fact]
    public async Task After_a_pause_for_one_class_that_class_is_logged_again()
    {
        CartItem during = new(), after = new(), nested = new();
        await SeedAsync(during, after, nested);
        await using var work = NewWork();
        var items = await work.Db.Set<CartItem>().Where(i => new[] { during.Id, after.Id, nested.Id }.Contains(i.Id)).ToListAsync();

        using (work.Unit.PauseLogging<CartItem>("outer"))
        {
            using (work.Unit.PauseLogging<CartItem>("inner"))
            {
                work.Db.Remove(items.Single(i => i.Id == during.Id));
                await work.SaveAsync();
            }

            work.Db.Remove(items.Single(i => i.Id == nested.Id)); // the outer pause still holds
            await work.SaveAsync();
        }

        work.Db.Remove(items.Single(i => i.Id == after.Id));
        await work.SaveAsync();

        Assert.Single(await LogsOfAsync(during.Id));
        Assert.Single(await LogsOfAsync(nested.Id));
        Assert.Equal(ChangeType.Delete, (await LastLogOfAsync(after.Id)).ChangeType);
    }

    [Fact]
    public async Task A_pause_for_a_class_holds_for_the_classes_derived_from_it()
    {
        var item = new SetItem();
        var card = new GiftCard();
        await using var work = NewWork();
        using (work.Unit.PauseLogging<ShopItem>("import"))
        {
            await work.AddAsync(item, card);
        }

        Assert.Empty(await LogsOfAsync(item.Id));
        Assert.Single(await LogsOfAsync(card.Id));
    }

    [Fact]
    public void A_reference_with_an_empty_GUID_is_refused()
    {
        var error = Assert.Throws<ArgumentException>(() => EntityReference.To<Order>(Guid.Empty));
        Assert.Contains("Order", error.Message);
    }

    [Theory, InlineData(true), InlineData(false)]
    public async Task A_context_pool_is_refused(bool validateScopes)
    {
        await using var services = new ServiceCollection()
            .AddDbContextPool<ShopContext>(o => o.UseSqlServer(Database.ConnectionString))
            .AddEntityHistory<ShopContext>()
            .BuildServiceProvider(validateScopes);
        await using var scope = services.CreateAsyncScope();

        var error = Assert.Throws<InvalidOperationException>(() => scope.ServiceProvider.GetRequiredService<ShopContext>());
        Assert.Contains("AddDbContextPool", error.Message);
    }

    [Fact]
    public async Task A_context_factory_works_when_it_is_scoped()
    {
        await using var services = new ServiceCollection()
            .AddDbContextFactory<ShopContext>(o => o.UseSqlServer(Database.ConnectionString), ServiceLifetime.Scoped)
            .AddEntityHistory<ShopContext>()
            .BuildServiceProvider(validateScopes: true);
        await using var scope = services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<UnitOfWork>().Actor = "Factory";
        var card = new GiftCard();
        await using var context = scope.ServiceProvider.GetRequiredService<IDbContextFactory<ShopContext>>().CreateDbContext();
        context.Add(card);
        await context.SaveChangesAsync();

        Assert.Equal("Factory", (await LastLogOfAsync(card.Id)).Actor);
    }

    [Fact]
    public async Task A_singleton_context_factory_is_refused()
    {
        await using var services = new ServiceCollection()
            .AddDbContextFactory<ShopContext>(o => o.UseSqlServer(Database.ConnectionString))
            .AddEntityHistory<ShopContext>()
            .BuildServiceProvider();

        Assert.Throws<InvalidOperationException>(() => services.GetRequiredService<IDbContextFactory<ShopContext>>());
    }
}
