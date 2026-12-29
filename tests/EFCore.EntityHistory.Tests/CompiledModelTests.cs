using EFCore.EntityHistory.Tests.CompiledModel;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace EFCore.EntityHistory.Tests;

public class CompiledModelTests(Database database) : DatabaseTest(database)
{
    [Fact]
    public async Task A_context_with_a_compiled_model_is_logged_in_the_same_way()
    {
        await using var services = new ServiceCollection()
            .AddDbContext<CompiledContext>(o => o.UseSqlServer(Database.ConnectionString).UseModel(CompiledContextModel.Instance))
            .AddEntityHistory<CompiledContext>()
            .BuildServiceProvider();
        await using var scope = services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<CompiledContext>();

        var card = new GiftCard();
        var item = new SetItem();
        context.AddRange(card, item);
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();

        var loaded = await context.Set<GiftCard>().SingleAsync(g => g.Id == card.Id);
        loaded.Balance = 5;
        var photo = new ItemPhoto { ShopItemId = item.Id };
        context.Add(photo);
        await context.SaveChangesAsync();

        Assert.Equal("""{"Balance":[0.00,5]}""", (await LastLogOfAsync(card.Id)).Change);
        var log = await LastLogOfAsync(photo.Id);
        Assert.Equal((typeof(SetItem).FullName, item.Id.ToString()), (log.RootEntityType, log.RootEntityId));

        var page = await context.GetLogsAsync(DateTime.UtcNow, 1, 10, EntityReference.To<GiftCard>(card.Id));
        Assert.Equal([ChangeType.Update, ChangeType.Create], page.Logs.Select(l => l.ChangeType));
        Assert.Equal(DateTimeKind.Utc, page.Logs[0].Timestamp.Kind);
    }
}
