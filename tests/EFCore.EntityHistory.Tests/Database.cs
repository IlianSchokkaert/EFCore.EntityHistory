using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

[assembly: AssemblyFixture(typeof(EFCore.EntityHistory.Tests.Database))]
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace EFCore.EntityHistory.Tests;

/// <summary>A real SQL Server database, made for one test run.</summary>
public sealed class Database : IAsyncLifetime
{
    /// <summary>LocalDB, or the server that the environment variable <c>ENTITYHISTORY_TEST_SERVER</c> names.</summary>
    public string ConnectionString { get; } =
        (Environment.GetEnvironmentVariable("ENTITYHISTORY_TEST_SERVER") ?? @"Server=(localdb)\MSSQLLocalDB;Integrated Security=true")
        + $";Database=EntityHistoryTests_{Guid.NewGuid():N}";

    public CommandCounter Commands { get; } = new();

    public ServiceProvider Services { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        Services = new ServiceCollection()
            .AddDbContext<ShopContext>(o => o.UseSqlServer(ConnectionString).AddInterceptors(Commands))
            .AddEntityHistory<ShopContext>()
            .BuildServiceProvider(validateScopes: true);

        await using var work = new Work(this);
        await work.Db.Database.EnsureCreatedAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await using (var work = new Work(this))
        {
            await work.Db.Database.EnsureDeletedAsync();
        }

        await Services.DisposeAsync();
    }
}

public sealed class CommandCounter : DbCommandInterceptor
{
    public List<string> Reads { get; } = [];

    public override InterceptionResult<DbDataReader> ReaderExecuting(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
    {
        Reads.Add(command.CommandText);
        return result;
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        Reads.Add(command.CommandText);
        return new(result);
    }
}

/// <summary>A scope with its context and unit of work.</summary>
public sealed class Work(Database database) : IAsyncDisposable
{
    private readonly AsyncServiceScope _scope = database.Services.CreateAsyncScope();

    public ShopContext Db => _scope.ServiceProvider.GetRequiredService<ShopContext>();

    public UnitOfWork Unit => _scope.ServiceProvider.GetRequiredService<UnitOfWork>();

    public async Task SaveAsync(bool async = true)
    {
        if (async)
        {
            await Db.SaveChangesAsync();
        }
        else
        {
            Db.SaveChanges();
        }
    }

    /// <summary>Saves new entities.</summary>
    public async Task AddAsync(params object[] entities)
    {
        Db.AddRange(entities);
        await Db.SaveChangesAsync();
    }

    public ValueTask DisposeAsync() => _scope.DisposeAsync();
}

public abstract class DatabaseTest(Database database)
{
    protected Database Database => database;

    protected Work NewWork() => new(database);

    protected async Task SeedAsync(params object[] entities)
    {
        await using var work = NewWork();
        await work.AddAsync(entities);
    }

    protected async Task<List<Log>> LogsOfAsync(Guid id)
    {
        await using var work = NewWork();
        return await work.Db.Logs.AsNoTracking().Where(l => l.EntityId == id.ToString()).OrderBy(l => l.Timestamp).ToListAsync();
    }

    protected async Task<Log> LastLogOfAsync(Guid id) => (await LogsOfAsync(id))[^1];
}
