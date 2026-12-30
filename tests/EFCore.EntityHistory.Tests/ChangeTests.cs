using System.Text.Json.JsonDiffPatch;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;

namespace EFCore.EntityHistory.Tests;

/// <summary>Which changes are logged, and what the log says.</summary>
public class ChangeTests(Database database) : DatabaseTest(database)
{
    [Theory, InlineData(true), InlineData(false)]
    public async Task A_create_log_has_the_filled_in_logged_fields(bool async)
    {
        var order = new Order { Comment = "Bel één keer", Total = 12.5m, Phone = "secret", Photo = [1], Tags = ["a"] };
        order.Address.Street = "secret";
        await using var work = NewWork();
        work.Db.Add(order);
        await work.SaveAsync(async);

        var log = Assert.Single(await LogsOfAsync(order.Id));
        Assert.Equal(ChangeType.Create, log.ChangeType);
        Assert.Equal("EFCore.EntityHistory.Tests.Order", log.EntityType);
        Assert.Contains("één", log.Change);
        AssertJson(
            $$"""{"Id":"{{order.Id}}","Comment":"Bel één keer","IsDeleted":false,"Status":"Booked","Total":12.5,"Address.City":"Ghent"}""",
            log.Change);
    }

    [Theory, InlineData(true), InlineData(false)]
    public async Task An_update_log_has_only_the_changed_fields_with_old_and_new_value(bool async)
    {
        var order = new Order { Comment = "Call first", Total = 10.00m };
        await SeedAsync(order);

        await using var work = NewWork();
        var loaded = await work.Db.Orders.SingleAsync(o => o.Id == order.Id);
        loaded.Comment = "Ring the bell";
        loaded.Total = 10m; // the same number
        loaded.Status = OrderStatus.Sent;
        loaded.Address.City = "Bruges";
        loaded.Phone = "secret";
        await work.SaveAsync(async);

        var log = await LastLogOfAsync(order.Id);
        Assert.Equal(ChangeType.Update, log.ChangeType);
        AssertJson(
            """{"Comment":["Call first","Ring the bell"],"Status":["Booked","Sent"],"Address.City":["Ghent","Bruges"]}""",
            log.Change);
    }

    [Fact]
    public async Task An_update_log_can_be_applied_and_undone_by_JsonDiffPatch()
    {
        var order = new Order { Comment = new string('a', 100) };
        await SeedAsync(order);
        await using var work = NewWork();
        var loaded = await work.Db.Orders.SingleAsync(o => o.Id == order.Id);
        loaded.Comment = new string('a', 100) + "b";
        await work.SaveAsync();

        var before = JsonNode.Parse((await LogsOfAsync(order.Id))[0].Change)!;
        var change = JsonNode.Parse((await LastLogOfAsync(order.Id)).Change)!;
        var document = before.DeepClone();

        JsonDiffPatcher.Patch(ref document, change);
        Assert.Equal(loaded.Comment, (string?)document!["Comment"]);

        JsonDiffPatcher.ReversePatch(ref document, change);
        Assert.True(JsonNode.DeepEquals(before, document));
    }

    [Fact]
    public async Task A_change_to_a_long_text_is_written_with_the_old_and_the_new_text_in_full()
    {
        var words = string.Join(' ', Enumerable.Repeat("brick", 1666)); // 9,995 characters
        var order = new Order { Comment = "first " + words };
        await SeedAsync(order);
        await using var work = NewWork();
        var loaded = await work.Db.Orders.SingleAsync(o => o.Id == order.Id);
        loaded.Comment = "other " + words;
        await work.SaveAsync();

        Assert.True(order.Comment.Length > 10_000);
        AssertJson($$"""{"Comment":["first {{words}}","other {{words}}"]}""", (await LastLogOfAsync(order.Id)).Change);
    }

    [Fact]
    public async Task Filling_in_a_field_is_written_as_an_added_value_and_emptying_it_as_a_removed_one()
    {
        var order = new Order();
        await SeedAsync(order);
        await using var work = NewWork();
        var loaded = await work.Db.Orders.SingleAsync(o => o.Id == order.Id);

        loaded.Comment = "x";
        await work.SaveAsync();
        AssertJson("""{"Comment":["x"]}""", (await LastLogOfAsync(order.Id)).Change);

        loaded.Comment = null;
        await work.SaveAsync();
        AssertJson("""{"Comment":["x",0,0]}""", (await LastLogOfAsync(order.Id)).Change);
    }

    [Fact]
    public async Task Filling_in_and_emptying_a_field_can_be_applied_and_undone_by_JsonDiffPatch_Net()
    {
        var order = new Order();
        await using var work = NewWork();
        await work.AddAsync(order);
        order.Comment = "x";
        await work.SaveAsync();
        order.Comment = null;
        await work.SaveAsync();

        var logs = await LogsOfAsync(order.Id);
        var (start, filledIn, emptied) = (JToken.Parse(logs[0].Change), JToken.Parse(logs[1].Change), JToken.Parse(logs[2].Change));
        var tool = new JsonDiffPatchDotNet.JsonDiffPatch();

        var afterFirst = tool.Patch(start.DeepClone(), filledIn);
        var afterSecond = tool.Patch(afterFirst.DeepClone(), emptied);
        Assert.True(JToken.DeepEquals(start, afterSecond), afterSecond.ToString(Newtonsoft.Json.Formatting.None));

        var undone = tool.Unpatch(afterFirst.DeepClone(), filledIn);
        Assert.True(JToken.DeepEquals(start, undone), undone.ToString(Newtonsoft.Json.Formatting.None));
    }

    [Theory, InlineData(true), InlineData(false)]
    public async Task Marking_an_entity_as_deleted_is_logged_as_a_delete(bool async)
    {
        var order = new Order { Comment = "bye" };
        await SeedAsync(order);
        await using var work = NewWork();
        var loaded = await work.Db.Orders.SingleAsync(o => o.Id == order.Id);
        loaded.IsDeleted = true;
        loaded.Total = 100;
        await work.SaveAsync(async);

        var log = await LastLogOfAsync(order.Id);
        Assert.Equal(ChangeType.Delete, log.ChangeType);
        Assert.Equal("bye", (string?)JsonNode.Parse(log.Change)!["Comment"]);
        Assert.DoesNotContain("TotalWithTax", log.Change); // the database computes it again during this save
    }

    [Fact]
    public async Task Changing_or_restoring_a_marked_entity_is_logged_as_an_update()
    {
        var order = new Order { IsDeleted = true };
        await SeedAsync(order);
        await using var work = NewWork();
        var loaded = await work.Db.Orders.IgnoreQueryFilters().SingleAsync(o => o.Id == order.Id);

        loaded.Comment = "still deleted";
        await work.SaveAsync();
        Assert.Equal(ChangeType.Update, (await LastLogOfAsync(order.Id)).ChangeType);

        loaded.IsDeleted = false;
        await work.SaveAsync();
        var log = await LastLogOfAsync(order.Id);
        Assert.Equal(ChangeType.Update, log.ChangeType);
        AssertJson("""{"IsDeleted":[true,false]}""", log.Change);
    }

    [Fact]
    public async Task A_field_named_IsDeleted_without_the_attribute_is_an_ordinary_field()
    {
        var card = new GiftCard();
        await using var work = NewWork();
        await work.AddAsync(card);
        card.IsDeleted = true;
        await work.SaveAsync();

        Assert.Equal(ChangeType.Update, (await LastLogOfAsync(card.Id)).ChangeType);
    }

    [Theory]
    [InlineData(true, true), InlineData(true, false), InlineData(false, true), InlineData(false, false)]
    public async Task Removing_an_entity_is_logged_whether_it_was_marked_or_not(bool marked, bool async)
    {
        var order = new Order { Comment = "bye", IsDeleted = marked };
        await SeedAsync(order);
        await using var work = NewWork();
        var loaded = await work.Db.Orders.IgnoreQueryFilters().SingleAsync(o => o.Id == order.Id);
        loaded.Comment = "never saved";
        work.Db.Remove(loaded);
        await work.SaveAsync(async);

        var log = await LastLogOfAsync(order.Id);
        Assert.Equal(ChangeType.Delete, log.ChangeType);
        Assert.Equal("bye", (string?)JsonNode.Parse(log.Change)!["Comment"]);
    }

    [Theory, InlineData(CascadeTimingOption.Immediate), InlineData(CascadeTimingOption.OnSaveChanges)]
    public async Task Loaded_children_removed_with_their_parent_are_logged(CascadeTimingOption timing)
    {
        var order = new Order { Lines = [new OrderLine()] };
        await SeedAsync(order);
        await using var work = NewWork();
        work.Db.ChangeTracker.CascadeDeleteTiming = Enum.Parse<Microsoft.EntityFrameworkCore.ChangeTracking.CascadeTiming>(timing.ToString());
        work.Db.Remove(await work.Db.Orders.Include(o => o.Lines).SingleAsync(o => o.Id == order.Id));
        await work.SaveAsync();

        var log = await LastLogOfAsync(order.Lines[0].Id);
        Assert.Equal(ChangeType.Delete, log.ChangeType);
        Assert.Equal(order.Id.ToString(), log.RootEntityId);
    }

    public enum CascadeTimingOption { Immediate, OnSaveChanges }

    [Fact]
    public async Task A_change_to_only_fields_that_are_not_logged_makes_no_log()
    {
        var order = new Order();
        await SeedAsync(order);
        await using var work = NewWork();
        var loaded = await work.Db.Orders.SingleAsync(o => o.Id == order.Id);
        loaded.Phone = "1";
        loaded.Photo = [1, 2];
        loaded.Tags.Add("x");
        loaded.Address.Street = "y";
        await work.SaveAsync();

        Assert.Single(await LogsOfAsync(order.Id));
    }

    [Fact]
    public async Task Only_classes_with_IEntity_and_without_NotLogged_are_logged()
    {
        await using var work = NewWork();
        var session = new Session();
        var country = new Country { Name = "Belgium" };
        var card = new GiftCard();
        await work.AddAsync(session, country, card);
        session.Data = "x";
        country.Name = "x";
        await work.SaveAsync();
        work.Db.RemoveRange(session, country);
        await work.SaveAsync();

        var log = await work.Db.Logs.SingleAsync(l => l.UnitOfWorkId == work.Unit.Id);
        Assert.Equal(card.Id.ToString(), log.EntityId);
    }

    [Fact]
    public async Task Bulk_updates_and_plain_SQL_are_not_logged()
    {
        var card = new GiftCard();
        await SeedAsync(card);
        await using var work = NewWork();
        await work.Db.Set<GiftCard>().Where(g => g.Id == card.Id).ExecuteUpdateAsync(s => s.SetProperty(g => g.Balance, 1));
        await work.Db.Database.ExecuteSqlAsync($"UPDATE GiftCard SET Balance = 2 WHERE Id = {card.Id}");

        Assert.Single(await LogsOfAsync(card.Id));
    }

    [Fact]
    public async Task An_ID_made_by_the_database_is_refused_instead_of_logged_wrong()
    {
        await using var work = NewWork();
        work.Db.Add(new DatabaseMade());

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => work.SaveAsync());
        Assert.Contains("DatabaseMade.Id", error.Message);
    }

    [Fact]
    public async Task What_an_interceptor_of_the_application_changes_is_logged_too()
    {
        await using var services = new ServiceCollection()
            .AddDbContext<ShopContext>(o => o.UseSqlServer(Database.ConnectionString).AddInterceptors(new SetsComment()))
            .AddEntityHistory<ShopContext>()
            .BuildServiceProvider();
        await using var scope = services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<ShopContext>();
        var order = new Order();
        context.Add(order);
        await context.SaveChangesAsync();

        Assert.Contains("by interceptor", (await LastLogOfAsync(order.Id)).Change);
    }

    private sealed class SetsComment : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            eventData.Context!.ChangeTracker.Entries<Order>().Single().Entity.Comment = "by interceptor";
            return new(result);
        }
    }

    private static void AssertJson(string expected, string actual) =>
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), JsonNode.Parse(actual)), actual);

    [Fact]
    public async Task A_complex_property_can_be_filled_in_and_emptied()
    {
        var order = new Order();
        await SeedAsync(order);
        Assert.DoesNotContain("BillingAddress", (await LastLogOfAsync(order.Id)).Change);
        await using var work = NewWork();
        var loaded = await work.Db.Orders.SingleAsync(o => o.Id == order.Id);

        loaded.BillingAddress = new Address { City = "Bruges", Street = "secret" };
        await work.SaveAsync();
        AssertJson("""{"BillingAddress.City":["Bruges"]}""", (await LastLogOfAsync(order.Id)).Change);

        loaded.BillingAddress = null;
        await work.SaveAsync();
        AssertJson("""{"BillingAddress.City":["Bruges",0,0]}""", (await LastLogOfAsync(order.Id)).Change);
    }

    [Fact]
    public async Task Lazy_loading_proxies_are_logged_under_the_name_of_their_class()
    {
        var order = new Order { Lines = [new OrderLine()] };
        await SeedAsync(order);
        await using var services = new ServiceCollection()
            .AddDbContext<ShopContext>(o => o.UseSqlServer(Database.ConnectionString).UseLazyLoadingProxies())
            .AddEntityHistory<ShopContext>()
            .BuildServiceProvider();
        await using var scope = services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<ShopContext>();
        var loaded = await context.Orders.SingleAsync(o => o.Id == order.Id);
        Assert.NotEqual(typeof(Order), loaded.GetType());
        loaded.Comment = "x";
        loaded.Lines[0].Quantity = 3;
        var note = new LineNote { OrderLineId = order.Lines[0].Id };
        context.Add(note);
        await context.SaveChangesAsync();

        Assert.Equal(typeof(Order).FullName, (await LastLogOfAsync(order.Id)).EntityType);
        foreach (var id in new[] { order.Lines[0].Id, note.Id })
        {
            var log = await LastLogOfAsync(id);
            Assert.Equal((typeof(Order).FullName, order.Id.ToString()), (log.RootEntityType, log.RootEntityId));
        }

        // Now the parents are not loaded, so the library looks them up itself.
        context.ChangeTracker.Clear();
        var second = new LineNote { OrderLineId = order.Lines[0].Id };
        context.Add(second);
        await context.SaveChangesAsync();
        Assert.Equal(order.Id.ToString(), (await LastLogOfAsync(second.Id)).RootEntityId);
    }

    [Fact]
    public async Task A_large_save_is_logged_completely_and_in_reasonable_time()
    {
        const int lines = 5000;
        var order = new Order { Lines = [.. Enumerable.Range(0, lines).Select(_ => new OrderLine())] };
        await using var work = NewWork();
        work.Db.Add(order);

        // Generous on purpose: it only fails when the time grows with the square of the number of lines.
        await work.SaveAsync().WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(lines + 1, await work.Db.Logs.CountAsync(l => l.RootEntityId == order.Id.ToString()));
    }
}
