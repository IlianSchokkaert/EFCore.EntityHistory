using EFCore.EntityHistory.Testing;
using Microsoft.EntityFrameworkCore;

namespace EFCore.EntityHistory.Tests
{
    /// <summary>What an application needs to test its own code that uses the library.</summary>
    public class TestingTests(Database database) : DatabaseTest(database)
    {
        [Fact]
        public async Task Logs_made_for_a_test_are_saved_and_read_like_any_other()
        {
            var order = EntityReference.To<Order>(Guid.NewGuid());
            var start = new DateTime(2020, 1, 1, 12, 0, 0, DateTimeKind.Utc);
            await using var work = NewWork();
            work.Db.AddRange(
                TestLog.Create(order, timestamp: start, actor: "Ann"),
                TestLog.Create(order, ChangeType.Update, """{"Comment":["Call first"]}""", start.AddHours(1), "Bob"),
                TestLog.Create(order, ChangeType.Delete, timestamp: start.AddHours(2), actor: "Ann"));
            await work.SaveAsync();

            var page = await work.Db.GetLogsAsync(latest: start.AddMinutes(90), page: 1, pageSize: 10, order);

            Assert.Equal([("Bob", ChangeType.Update), ("Ann", ChangeType.Create)], page.Logs.Select(l => (l.Actor, l.ChangeType)));
        }

        [Fact]
        public void A_log_made_for_a_test_has_what_the_test_gave_and_is_complete_without_it()
        {
            var line = EntityReference.To<OrderLine>(Guid.NewGuid());
            var order = EntityReference.To<Order>(Guid.NewGuid());
            var (id, unitOfWork) = (Guid.NewGuid(), Guid.NewGuid());

            var given = TestLog.Create(line, ChangeType.Delete, """{"Quantity":2}""", new DateTime(2020, 1, 1), "Ann", order, unitOfWork, id);
            Assert.Equal(
                (id, line.Type, line.Id, order.Type, order.Id, ChangeType.Delete, """{"Quantity":2}""", new DateTime(2020, 1, 1), "Ann", unitOfWork),
                (given.Id, given.EntityType, given.EntityId, given.RootEntityType, given.RootEntityId, given.ChangeType, given.Change,
                    given.Timestamp, given.Actor, given.UnitOfWorkId));

            var before = DateTime.UtcNow;
            var plain = TestLog.Create(line);
            Assert.Equal(
                (line.Type, line.Id, line.Type, line.Id, ChangeType.Create, "{}", "Anonymous"),
                (plain.EntityType, plain.EntityId, plain.RootEntityType, plain.RootEntityId, plain.ChangeType, plain.Change, plain.Actor));
            Assert.InRange(plain.Timestamp, before, DateTime.UtcNow);
            Assert.NotEqual(Guid.Empty, plain.Id);
            Assert.NotEqual(Guid.Empty, plain.UnitOfWorkId);
        }
    }
}

namespace EFCore.EntityHistory.Tests.Readme
{
    /// <summary>The section "Test your own code" of the README, with the classes of its quick start.</summary>
    public class ReadmeTestingTests
    {
        [Fact]
        public async Task The_test_setup_of_the_README_logs_with_the_actor_of_the_test()
        {
            // Copied from the README.
            var unitOfWork = new UnitOfWork { Actor = "Ann" };
            var options = new DbContextOptionsBuilder<ShopContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .UseEntityHistory(unitOfWork)
                .Options;

            await using var context = new ShopContext(options);
            context.Add(new Order { Comment = "Call first" });
            await context.SaveChangesAsync();

            var log = await context.Set<Log>().SingleAsync();
            Assert.Equal("Ann", log.Actor);
            // End of the copy.

            Assert.Equal((ChangeType.Create, typeof(Order).FullName), (log.ChangeType, log.EntityType));
        }
    }

    public class Order : IEntity
    {
        public Guid Id { get; set; }
        public string? Comment { get; set; }
        public List<OrderLine> Lines { get; set; } = [];
    }

    public class OrderLine : IEntity
    {
        public Guid Id { get; set; }
        public int Quantity { get; set; }

        [Parent]
        public Guid OrderId { get; set; }
    }

    public class ShopContext(DbContextOptions<ShopContext> options) : DbContext(options)
    {
        public DbSet<Order> Orders => Set<Order>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.AddEntityHistory();
        }
    }
}
