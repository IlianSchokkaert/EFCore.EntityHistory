using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.Extensions.DependencyInjection;

namespace EFCore.EntityHistory.Tests;

/// <summary>How logs are kept, protected and read.</summary>
public class LogTests(Database database) : DatabaseTest(database)
{
    [Fact]
    public async Task A_migration_of_the_application_makes_the_log_table()
    {
        await using var work = NewWork();
        var model = work.Db.GetService<IDesignTimeModel>().Model.GetRelationalModel();
        var operations = work.Db.GetService<IMigrationsModelDiffer>().GetDifferences(null, model);

        Assert.Contains(operations.OfType<CreateTableOperation>(), o => o.Name == "EntityHistoryLogs");
    }

    [Fact]
    public async Task A_log_has_the_moment_of_the_change_in_UTC()
    {
        var card = new GiftCard();
        var before = DateTime.UtcNow;
        await SeedAsync(card);

        var log = await LastLogOfAsync(card.Id);
        Assert.InRange(log.Timestamp, before, DateTime.UtcNow);
        Assert.Equal(DateTimeKind.Utc, log.Timestamp.Kind);
    }

    [Theory]
    [InlineData(true, true), InlineData(true, false), InlineData(false, true), InlineData(false, false)]
    public async Task A_save_that_changes_or_removes_a_log_is_refused(bool remove, bool async)
    {
        var card = new GiftCard();
        await SeedAsync(card);
        await using var work = NewWork();
        var log = await work.Db.Logs.SingleAsync(l => l.EntityId == card.Id.ToString());
        if (remove)
        {
            work.Db.Remove(log);
        }
        else
        {
            work.Db.Entry(log).Property(l => l.Actor).CurrentValue = "Someone else";
        }

        var other = new GiftCard();
        work.Db.Add(other);
        using (work.Unit.PauseLogging("doesn't help"))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => work.SaveAsync(async));
        }

        Assert.Equal("Anonymous", Assert.Single(await LogsOfAsync(card.Id)).Actor);
        Assert.False(await work.Db.Set<GiftCard>().AnyAsync(g => g.Id == other.Id));
    }

    [Theory, InlineData(true), InlineData(false)]
    public async Task A_retry_after_a_concurrency_conflict_logs_the_change_once(bool async)
    {
        var order = new Order { Comment = "old" };
        await SeedAsync(order);
        await using var work = NewWork();
        var loaded = await work.Db.Orders.SingleAsync(o => o.Id == order.Id);
        await work.Db.Database.ExecuteSqlAsync($"UPDATE Orders SET Total = 5 WHERE Id = {order.Id}");

        loaded.Comment = "first try";
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => work.SaveAsync(async));
        Assert.Empty(work.Db.ChangeTracker.Entries<Log>());
        Assert.Single(await LogsOfAsync(order.Id));

        var entry = work.Db.Entry(loaded);
        entry.OriginalValues.SetValues((await entry.GetDatabaseValuesAsync())!);
        loaded.Comment = "second try";
        await work.SaveAsync(async);

        var logs = await LogsOfAsync(order.Id);
        Assert.Equal(2, logs.Count);
        Assert.Contains("""["old","second try"]""", logs[1].Change);
    }

    [Theory, InlineData(true), InlineData(false)]
    public async Task A_failed_save_keeps_no_log_and_the_next_save_does_not_write_it(bool async)
    {
        var orphan = new OrderLine { OrderId = Guid.NewGuid() }; // no such order
        var card = new GiftCard();
        await using var work = NewWork();
        work.Db.AddRange(orphan, card);
        await Assert.ThrowsAsync<DbUpdateException>(() => work.SaveAsync(async));
        Assert.Empty(work.Db.ChangeTracker.Entries<Log>());
        Assert.Empty(await LogsOfAsync(card.Id));

        work.Db.Entry(orphan).State = EntityState.Detached;
        await work.SaveAsync(async);

        Assert.Empty(await LogsOfAsync(orphan.Id));
        Assert.Single(await LogsOfAsync(card.Id));
    }

    [Theory, InlineData(true), InlineData(false)]
    public async Task A_save_stopped_by_a_later_interceptor_leaves_its_logs_until_the_next_save(bool async)
    {
        var stops = new StopsTheSave();
        await using var services = new ServiceCollection()
            .AddDbContext<ShopContext>(o => o.UseSqlServer(Database.ConnectionString))
            .AddEntityHistory<ShopContext>()
            .ConfigureDbContext<ShopContext>(o => o.AddInterceptors(stops)) // after the one of the library
            .BuildServiceProvider(validateScopes: true);
        await using var scope = services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<ShopContext>();
        var card = new GiftCard();
        context.Add(card);

        await Assert.ThrowsAsync<StopsTheSave.Stopped>(SaveAsync);

        // On purpose: Entity Framework tells nobody that an interceptor stopped a save, so the library can't take its
        // logs away at that moment. The README says so under "Good to know".
        var left = Assert.Single(context.ChangeTracker.Entries<Log>());
        Assert.Equal(EntityState.Added, left.State);

        stops.Stops = false;
        await SaveAsync();

        Assert.Equal(EntityState.Detached, left.State);
        Assert.Equal(EntityState.Unchanged, Assert.Single(context.ChangeTracker.Entries<Log>()).State);
        Assert.Single(await LogsOfAsync(card.Id));

        async Task SaveAsync() => _ = async ? await context.SaveChangesAsync() : context.SaveChanges();
    }

    private sealed class StopsTheSave : SaveChangesInterceptor
    {
        public sealed class Stopped : Exception;

        public bool Stops { get; set; } = true;

        public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result) =>
            Stops ? throw new Stopped() : result;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            Stops ? throw new Stopped() : new(result);
    }

    [Fact]
    public async Task Leftovers_of_a_failed_save_are_not_written_by_a_paused_save()
    {
        var orphan = new OrderLine { OrderId = Guid.NewGuid() };
        await using var work = NewWork();
        work.Db.Add(orphan);
        await Assert.ThrowsAsync<DbUpdateException>(() => work.SaveAsync());
        work.Db.Entry(orphan).State = EntityState.Detached;
        using (work.Unit.PauseLogging("test"))
        {
            await work.AddAsync(new GiftCard());
        }

        Assert.Empty(await LogsOfAsync(orphan.Id));
    }

    [Fact]
    public async Task When_the_log_cannot_be_written_the_change_is_not_kept_either()
    {
        var card = new GiftCard();
        await using var work = NewWork();
        work.Unit.Actor = null!;
        work.Db.Add(card);
        await Assert.ThrowsAsync<DbUpdateException>(() => work.SaveAsync());

        Assert.False(await work.Db.Set<GiftCard>().AnyAsync(g => g.Id == card.Id));
    }

    [Fact]
    public async Task Logs_can_be_deleted_with_a_bulk_delete()
    {
        var card = new GiftCard();
        await SeedAsync(card);
        await using var work = NewWork();
        await work.Db.Logs.Where(l => l.EntityId == card.Id.ToString()).ExecuteDeleteAsync();

        Assert.Empty(await LogsOfAsync(card.Id));
    }

    [Fact]
    public async Task Pages_go_from_new_to_old_and_new_logs_do_not_shift_them()
    {
        await using var work = NewWork();
        await work.Db.Logs.ExecuteDeleteAsync();
        Assert.Null((await work.Db.GetLogsAsync(DateTime.UtcNow, 1, 2)).Newest);

        var cards = Enumerable.Range(0, 5).Select(_ => new GiftCard()).ToList();
        foreach (var card in cards)
        {
            await work.AddAsync(card);
        }

        var latest = (await LastLogOfAsync(cards[4].Id)).Timestamp;
        var late = new GiftCard();
        await work.AddAsync(late);

        var pages = new List<LogPage>();
        for (var page = 1; page <= 4; page++)
        {
            pages.Add(await work.Db.GetLogsAsync(latest, page, 2));
        }

        Assert.Equal([2, 2, 1, 0], pages.Select(p => p.Logs.Count));
        Assert.Equal(
            cards.Select(c => c.Id.ToString()).Reverse(),
            pages.SelectMany(p => p.Logs).Select(l => l.EntityId));

        var newest = (await LastLogOfAsync(late.Id)).Timestamp;
        Assert.All(pages, p => Assert.Equal(newest, p.Newest));
    }

    [Fact]
    public async Task The_history_of_an_entity_has_its_own_logs_and_those_it_is_the_root_of()
    {
        var order = new Order { Lines = [new OrderLine()] };
        var other = new Order { Lines = [new OrderLine()] };
        await SeedAsync(order, other);
        await using var work = NewWork();

        var page = await work.Db.GetLogsAsync(DateTime.UtcNow, 1, 10, EntityReference.To<Order>(order.Id));
        Assert.Equal(
            new[] { order.Id.ToString(), order.Lines[0].Id.ToString() }.Order(),
            page.Logs.Select(l => l.EntityId).Order());

        var line = await work.Db.GetLogsAsync(DateTime.UtcNow, 1, 10, EntityReference.To<OrderLine>(order.Lines[0].Id));
        Assert.Single(line.Logs);

        var sameIdOtherType = await work.Db.GetLogsAsync(DateTime.UtcNow, 1, 10, EntityReference.To<GiftCard>(order.Id));
        Assert.Empty(sameIdOtherType.Logs);
    }

    [Fact]
    public async Task The_filter_and_the_order_of_GetLogsAsync_combine_with_filters_of_the_application()
    {
        var order = new Order { Lines = [new OrderLine()] };
        var other = new Order();
        await SaveAsAsync("Ann", async db => await db.AddRangeAsync(order, other));
        await SaveAsAsync("Bob", async db => (await db.Orders.SingleAsync(o => o.Id == order.Id)).Comment = "by Bob");
        await SaveAsAsync("Ann", async db => (await db.Set<OrderLine>().SingleAsync(l => l.OrderId == order.Id)).Quantity = 5);

        await using var work = NewWork();
        var logs = await work.Db.Set<Log>().AsNoTracking()
            .ForEntity(EntityReference.To<Order>(order.Id))
            .Where(l => l.Actor == "Ann")
            .NewestFirst()
            .ToListAsync();

        Assert.Equal(3, logs.Count); // the order and its line, and the change to the line
        Assert.All(logs, log => Assert.Equal("Ann", log.Actor));
        Assert.Equal((ChangeType.Update, order.Lines[0].Id.ToString()), (logs[0].ChangeType, logs[0].EntityId));
        Assert.Equal(logs.OrderByDescending(l => l.Timestamp).ThenByDescending(l => l.Id), logs);

        var page = await work.Db.GetLogsAsync(DateTime.UtcNow, 1, 10, EntityReference.To<Order>(order.Id));
        Assert.Equal(logs.Select(l => l.Id), page.Logs.Where(l => l.Actor == "Ann").Select(l => l.Id));

        async Task SaveAsAsync(string actor, Func<ShopContext, Task> change)
        {
            await using var scope = NewWork();
            scope.Unit.Actor = actor;
            await change(scope.Db);
            await scope.SaveAsync();
        }
    }

    [Fact]
    public async Task A_retry_after_a_cancelled_save_logs_the_change_once()
    {
        var card = new GiftCard();
        await using var work = NewWork();
        work.Db.Add(card);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => work.Db.SaveChangesAsync(new CancellationToken(canceled: true)));
        Assert.Empty(work.Db.ChangeTracker.Entries<Log>());
        Assert.Empty(await LogsOfAsync(card.Id));

        await work.SaveAsync();

        Assert.Single(await LogsOfAsync(card.Id));
    }

    [Theory, InlineData(true), InlineData(false)]
    public async Task A_save_that_is_rolled_back_and_repeated_logs_the_change_once(bool async)
    {
        var card = new GiftCard();
        await using var work = NewWork();
        work.Db.Add(card);
        await using (var transaction = await work.Db.Database.BeginTransactionAsync())
        {
            // The changes stay pending, so that they can be saved again.
            _ = async
                ? await work.Db.SaveChangesAsync(acceptAllChangesOnSuccess: false)
                : work.Db.SaveChanges(acceptAllChangesOnSuccess: false);
            await transaction.RollbackAsync();
        }

        Assert.Empty(await LogsOfAsync(card.Id));
        await work.SaveAsync(async);

        Assert.Single(await LogsOfAsync(card.Id));
    }

    [Fact]
    public async Task Later_saves_leave_existing_logs_as_they_are()
    {
        var order = new Order { Comment = "old", Lines = [new OrderLine()] };
        await using var work = NewWork();
        await work.AddAsync(order);
        var before = await AllAsync();

        order.Comment = "new";
        await work.SaveAsync();
        work.Db.Remove(order);
        await work.SaveAsync();

        var after = await AllAsync();
        Assert.Equal(before.Count + 3, after.Count); // the update, and the removal of the order and its line
        Assert.All(before, log => Assert.Equal(log.Value, after[log.Key]));

        async Task<Dictionary<Guid, string>> AllAsync()
        {
            await using var reader = NewWork();
            return await reader.Db.Logs.AsNoTracking().ToDictionaryAsync(l => l.Id, l => System.Text.Json.JsonSerializer.Serialize(l));
        }
    }

    [Theory, InlineData(0, 1), InlineData(-1, 1), InlineData(1, 0)]
    public async Task A_page_number_or_page_size_below_one_is_refused(int page, int pageSize)
    {
        await using var work = NewWork();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => work.Db.GetLogsAsync(DateTime.UtcNow, page, pageSize));
    }

    [Fact]
    public void A_latest_moment_in_local_time_is_converted_to_UTC()
    {
        // Checked on the converter, because on a computer that runs in UTC a query would show no difference.
        using var scope = Database.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<ShopContext>();
        var converter = context.Model.FindEntityType(typeof(Log))!.FindProperty(nameof(Log.Timestamp))!.GetValueConverter()!;
        var local = new DateTime(2026, 7, 1, 12, 0, 0, DateTimeKind.Local);

        Assert.Equal(local.ToUniversalTime(), converter.ConvertToProvider(local));
    }

    [Fact]
    public async Task Logs_can_be_read_up_to_a_moment_in_local_time()
    {
        var card = new GiftCard();
        await SeedAsync(card);
        var made = (await LastLogOfAsync(card.Id)).Timestamp.ToLocalTime();
        await using var work = NewWork();
        var entity = EntityReference.To<GiftCard>(card.Id);

        Assert.Single((await work.Db.GetLogsAsync(made, 1, 10, entity)).Logs);
        Assert.Empty((await work.Db.GetLogsAsync(made.AddTicks(-1), 1, 10, entity)).Logs);
    }
}
