using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace EFCore.EntityHistory;

/// <summary>The calls with which an application uses the library.</summary>
public static class EntityHistoryExtensions
{
    /// <summary>Logs the saves of <typeparamref name="TContext"/>. Call it after <c>AddDbContext</c>.</summary>
    public static IServiceCollection AddEntityHistory<TContext>(this IServiceCollection services) where TContext : DbContext =>
        services.AddEntityHistory<TContext>(_ => { });

    /// <summary>Logs the saves of <typeparamref name="TContext"/>. Call it after <c>AddDbContext</c>.</summary>
    /// <param name="services">The services of the application.</param>
    /// <param name="configure">Sets the options. They are shared by all contexts that are registered.</param>
    public static IServiceCollection AddEntityHistory<TContext>(
        this IServiceCollection services, Action<EntityHistoryOptions> configure) where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(configure);

        // One instance, also when several contexts are registered, so that a later call adds to what an earlier one set.
        var registered = services.FirstOrDefault(s => s.ServiceType == typeof(EntityHistoryOptions))?.ImplementationInstance;
        if (registered is not EntityHistoryOptions history)
        {
            history = new EntityHistoryOptions();
            services.AddSingleton(history);
        }

        configure(history);

        services.TryAddSingleton<RootServices>();
        services.TryAddScoped(provider => new UnitOfWork(() => history.Actor?.Invoke(provider)));

        return services.ConfigureDbContext<TContext>((provider, options) =>
        {
            // With singleton options (a pool, or a context factory by default) every scope would silently share one unit
            // of work, and so one actor.
            if (ReferenceEquals(provider, provider.GetRequiredService<RootServices>().Provider))
            {
                throw new InvalidOperationException(
                    $"Entity History needs a {typeof(TContext).Name} per scope. Register it with AddDbContext, or with "
                    + "AddDbContextFactory and ServiceLifetime.Scoped, not with AddDbContextPool, and resolve it in a scope.");
            }

            options.UseEntityHistory(provider.GetRequiredService<UnitOfWork>());
        });
    }

    /// <summary>
    /// Logs the saves of a context that isn't made by the services, like one in a test. With <c>AddDbContext</c>, call
    /// <see cref="AddEntityHistory{TContext}(IServiceCollection)"/> instead, which gives every scope its own unit of work.
    /// </summary>
    /// <param name="options">The options of the context.</param>
    /// <param name="unitOfWork">Says who makes the changes. Give contexts that work together the same one.</param>
    public static DbContextOptionsBuilder UseEntityHistory(this DbContextOptionsBuilder options, UnitOfWork unitOfWork)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(unitOfWork);

        return options.AddInterceptors(new EntityHistoryInterceptor(unitOfWork));
    }

    /// <inheritdoc cref="UseEntityHistory(DbContextOptionsBuilder, UnitOfWork)"/>
    public static DbContextOptionsBuilder<TContext> UseEntityHistory<TContext>(
        this DbContextOptionsBuilder<TContext> options, UnitOfWork unitOfWork) where TContext : DbContext
    {
        ((DbContextOptionsBuilder)options).UseEntityHistory(unitOfWork);
        return options;
    }

    /// <summary>
    /// Gives the unit of work that the saves of this context are logged with: the one of its scope with
    /// <c>AddEntityHistory</c>, or the one that was given to <c>UseEntityHistory</c>. For code that has only the context.
    /// </summary>
    /// <param name="context">A context whose saves are logged.</param>
    /// <exception cref="InvalidOperationException">The saves of this context aren't logged.</exception>
    public static UnitOfWork GetUnitOfWork(this DbContext context) =>
        context.FindUnitOfWork()
            ?? throw new InvalidOperationException(
                $"The saves of this {context.GetType().Name} aren't logged, so it has no unit of work. Register it with "
                + $"AddEntityHistory<{context.GetType().Name}>(), or give its options UseEntityHistory(unitOfWork).");

    /// <summary>
    /// Gives the unit of work like <see cref="GetUnitOfWork"/>, or null when the saves of this context aren't logged. For
    /// code that also runs on a context without the library, like one in a test.
    /// </summary>
    /// <param name="context">A context whose saves may be logged.</param>
    public static UnitOfWork? FindUnitOfWork(this DbContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var interceptors = context.GetService<IDbContextOptions>().FindExtension<CoreOptionsExtension>()?.Interceptors;

        return interceptors?.OfType<EntityHistoryInterceptor>().LastOrDefault()?.UnitOfWork;
    }

    /// <summary>Adds the log table to the model. Call it in <c>OnModelCreating</c>, then make a migration.</summary>
    public static ModelBuilder AddEntityHistory(this ModelBuilder modelBuilder) =>
        modelBuilder.AddEntityHistory(EntityTypeNames.WithNamespace);

    /// <summary>Adds the log table to the model. Call it in <c>OnModelCreating</c>, then make a migration.</summary>
    /// <param name="modelBuilder">The model of the context.</param>
    /// <param name="typeNames">How the table keeps the names of entity classes.</param>
    public static ModelBuilder AddEntityHistory(this ModelBuilder modelBuilder, EntityTypeNames typeNames)
    {
        if (!Enum.IsDefined(typeNames))
        {
            throw new ArgumentOutOfRangeException(nameof(typeNames), typeNames, null);
        }

        return modelBuilder.Entity<Log>(log =>
        {
            log.ToTable("EntityHistoryLogs");
            log.Property(l => l.Id).ValueGeneratedNever();
            // Together with an ID, 400 is the most that fits in an index of SQL Server.
            log.Property(l => l.EntityType).HasMaxLength(400);
            log.Property(l => l.EntityId).HasMaxLength(450);
            log.Property(l => l.RootEntityType).HasMaxLength(400);
            log.Property(l => l.RootEntityId).HasMaxLength(450);
            log.Property(l => l.ChangeType).HasConversion<string>().HasMaxLength(10);
            log.Property(l => l.Timestamp).HasConversion(
                time => time.Kind == DateTimeKind.Local ? time.ToUniversalTime() : time,
                time => DateTime.SpecifyKind(time, DateTimeKind.Utc));

            log.HasIndex(l => l.Timestamp);
            log.HasIndex(l => new { l.EntityType, l.EntityId });
            log.HasIndex(l => new { l.RootEntityType, l.RootEntityId });

            // As a conversion, so that it also applies to every query: a filter on the full name of a class, like the
            // one of an EntityReference, finds the short name in the table.
            if (typeNames == EntityTypeNames.WithoutNamespace)
            {
                log.Property(l => l.EntityType).HasConversion(name => EntityReference.WithoutNamespace(name), name => name);
                log.Property(l => l.RootEntityType).HasConversion(name => EntityReference.WithoutNamespace(name), name => name);
            }
        });
    }

    /// <summary>Gets one page of logs, from new to old.</summary>
    /// <param name="context">The context whose logs are wanted.</param>
    /// <param name="latest">Newer logs are left out, so that they don't shift the pages. In UTC.</param>
    /// <param name="page">The page number, from 1.</param>
    /// <param name="pageSize">The number of logs on a page.</param>
    /// <param name="entity">When given: only the logs that have it as entity or as root entity.</param>
    /// <param name="cancellationToken">Cancels the query.</param>
    public static async Task<LogPage> GetLogsAsync(
        this DbContext context,
        DateTime latest,
        int page,
        int pageSize,
        EntityReference? entity = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(page, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);

        var all = context.Set<Log>().AsNoTracking();
        var wanted = all.Where(l => l.Timestamp <= latest);

        if (entity is not null)
        {
            wanted = wanted.ForEntity(entity);
        }

        var logs = await wanted
            .NewestFirst()
            .Skip((page - 1) * pageSize).Take(pageSize)
            .ToListAsync(cancellationToken);

        return new LogPage(logs, await all.MaxAsync(l => (DateTime?)l.Timestamp, cancellationToken));
    }

    /// <summary>
    /// Keeps the history of one entity: the logs that have it as entity or as root entity. For a query of your own on
    /// <c>context.Set&lt;Log&gt;()</c>; <see cref="GetLogsAsync"/> uses it too.
    /// </summary>
    /// <param name="logs">The logs to filter.</param>
    /// <param name="entity">The entity whose history is wanted.</param>
    public static IQueryable<Log> ForEntity(this IQueryable<Log> logs, EntityReference entity)
    {
        ArgumentNullException.ThrowIfNull(logs);
        ArgumentNullException.ThrowIfNull(entity);

        var (type, id) = entity;
        return logs.Where(l => (l.EntityType == type && l.EntityId == id) || (l.RootEntityType == type && l.RootEntityId == id));
    }

    /// <summary>
    /// Puts logs in the order of <see cref="GetLogsAsync"/>: from new to old. Logs of the same moment are always in the
    /// same order, so pages made with <c>Skip</c> and <c>Take</c> don't overlap.
    /// </summary>
    /// <param name="logs">The logs to order.</param>
    public static IOrderedQueryable<Log> NewestFirst(this IQueryable<Log> logs)
    {
        ArgumentNullException.ThrowIfNull(logs);

        return logs.OrderByDescending(l => l.Timestamp).ThenByDescending(l => l.Id);
    }

    private sealed class RootServices(IServiceProvider provider)
    {
        public IServiceProvider Provider => provider;
    }
}

/// <summary>How the log table keeps the names of entity classes.</summary>
public enum EntityTypeNames
{
    /// <summary>With the namespace, like <c>Shop.Sales.Order</c>. Two classes with the same name stay apart.</summary>
    WithNamespace,

    /// <summary>
    /// Without the namespace, like <c>Order</c>. Moving a class to another namespace then keeps its history together, and
    /// two classes with the same name share one.
    /// </summary>
    WithoutNamespace
}

/// <summary>One page of logs.</summary>
/// <param name="Logs">The logs, from new to old.</param>
/// <param name="Newest">The date and time of the newest of all logs in UTC, or null when there are none.</param>
public sealed record LogPage(IReadOnlyList<Log> Logs, DateTime? Newest);
