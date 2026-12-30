# EFCore.EntityHistory

Records every change to the entities your application wants logged: who changed what, when, and from what to what.

- **Automatic.** A normal `SaveChanges` or `SaveChangesAsync` writes the history. There is nothing to call for each change.
- **Reliable.** Logs are written in the same save as the changes, so both are kept, or neither. A save that changes or removes a log is refused.
- **Grouped.** A change to an order line is part of the history of its order.
- **Small.** One table in your own database, and no dependencies other than Entity Framework Core.

**Requirements:** .NET 10, Entity Framework Core 10 and SQL Server.

- [Quick start](#quick-start)
- [Add it to your application](#add-it-to-your-application)
- [Use your own table](#use-your-own-table)
- [Choose what is logged](#choose-what-is-logged)
- [Say who makes the changes](#say-who-makes-the-changes)
- [Read the logs](#read-the-logs)
- [Delete logs](#delete-logs)
- [Test your own code](#test-your-own-code)
- [What isn't logged](#what-isnt-logged)
- [Good to know](#good-to-know)
- [Release notes](#release-notes)

## Quick start

A complete application to try it out. It uses SQL Server LocalDB; change the connection string for another SQL Server.

1. Make a project and add the packages:

   ```
   dotnet new web -n Shop
   cd Shop
   dotnet add package EFCore.EntityHistory
   dotnet add package Microsoft.EntityFrameworkCore.SqlServer --version 10.*
   dotnet add package Microsoft.EntityFrameworkCore.Design --version 10.*
   ```

2. Replace the contents of `Program.cs`:

   ```csharp
   using EFCore.EntityHistory;
   using Microsoft.EntityFrameworkCore;

   var builder = WebApplication.CreateBuilder(args);

   builder.Services.AddDbContext<ShopContext>(options => options.UseSqlServer(
       @"Server=(localdb)\MSSQLLocalDB;Database=Shop;Integrated Security=true"));
   builder.Services.AddEntityHistory<ShopContext>();

   var app = builder.Build();

   app.MapGet("/", async (ShopContext context, UnitOfWork unitOfWork) =>
   {
       unitOfWork.Actor = "Ann";

       var order = new Order { Comment = "Call first", Lines = [new OrderLine { Quantity = 2 }] };
       context.Add(order);
       await context.SaveChangesAsync();

       order.Comment = "Ring the bell";
       await context.SaveChangesAsync();

       var page = await context.GetLogsAsync(DateTime.UtcNow, page: 1, pageSize: 50, EntityReference.To<Order>(order.Id));
       return string.Join("\n", page.Logs.Select(log => $"{log.Actor} {log.ChangeType} {log.EntityType} {log.Change}"));
   });

   app.Run();
   ```

3. Add a file `Shop.cs`:

   ```csharp
   using EFCore.EntityHistory;
   using Microsoft.EntityFrameworkCore;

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
   ```

4. Make the database and start the application:

   ```
   dotnet tool install --global dotnet-ef
   dotnet ef migrations add First
   dotnet ef database update
   dotnet run
   ```

   Skip the first line if you already have `dotnet-ef`.

5. Open the address that `dotnet run` shows. You see the history of the order, from new to old:

   ```
   Ann Update Order {"Comment":["Call first","Ring the bell"]}
   Ann Create OrderLine {"Id":"87274de6-…","OrderId":"101ab630-…","Quantity":2}
   Ann Create Order {"Id":"101ab630-…","Comment":"Call first"}
   ```

   The two `Create` logs can be in the other order.

## Add it to your application

```
dotnet add package EFCore.EntityHistory
```

1. In `Program.cs`, register it after your context, so that your own interceptors run first:

   ```csharp
   builder.Services.AddDbContext<ShopContext>(/* as you have it now */);
   builder.Services.AddEntityHistory<ShopContext>();
   ```

   Do you use `AddDbContextPool` or `AddDbContextFactory`? Read [Good to know](#good-to-know) first.

2. In your context, add the log table to the model:

   ```csharp
   protected override void OnModelCreating(ModelBuilder modelBuilder)
   {
       // your own configuration

       modelBuilder.AddEntityHistory();
   }
   ```

3. Put `IEntity` on the classes you want logged. See [Choose what is logged](#choose-what-is-logged).

4. Make a migration and apply it, as for your own tables. It adds the table `EntityHistoryLogs`. The library never creates or changes a table itself.

   ```
   dotnet ef migrations add AddEntityHistory
   dotnet ef database update
   ```

Every file that uses the library needs `using EFCore.EntityHistory;`.

## Use your own table

`AddEntityHistory()` maps the logs to a new table `EntityHistoryLogs`. What you configure for `Log` after that call wins, so you can map the logs onto a table that you already have:

```csharp
modelBuilder.AddEntityHistory();
modelBuilder.Entity<Log>(log =>
{
    log.ToTable("AuditTrail");
    log.Property(l => l.EntityId).HasColumnName("Key").HasConversion<Guid>();
    log.Property(l => l.RootEntityId).HasColumnName("RootKey").HasConversion<Guid>();
    log.Property(l => l.ChangeType).HasColumnName("Action").HasConversion<int>();
    log.Property(l => l.Timestamp).HasColumnName("At");
});
```

You can change the name of the table and of every column, and the type of a column with a conversion. Reading with `GetLogsAsync` and with `EntityReference` keeps working. Two things to check:

- **IDs as `uniqueidentifier`:** `HasConversion<Guid>()` fits when every ID is a GUID. The ID of a root can be something else, when a `[Parent]` points to a class without `IEntity`.
- **The change type as a number:** `Create` is 1, `Update` is 2 and `Delete` is 3.

### Rows from before the library

Does your table have rows without an actor or without a root? Then those columns are `NULL` there, and reading such a row fails with a `SqlNullValueException`, because `Log` expects a value. Say that the three properties can be empty:

```csharp
modelBuilder.Entity<Log>(log =>
{
    log.Property(l => l.Actor).IsRequired(false);
    log.Property(l => l.RootEntityType).IsRequired(false);
    log.Property(l => l.RootEntityId).IsRequired(false);
});
```

`Actor`, `RootEntityType` and `RootEntityId` are then `null` for those rows, although their type is `string`, so check for it where you read them. A save always fills in all three. Such a row is only found by its entity, and not by a root.

### Type names without namespace

The table keeps the name of a class with its namespace, like `Shop.Sales.Order`. To keep `Order`:

```csharp
modelBuilder.AddEntityHistory(EntityTypeNames.WithoutNamespace);
```

`EntityReference.To<Order>(id)` and your own filters on `EntityType` and `RootEntityType` still find the logs, because the name is shortened on its way to the database. A log that you read has the short name. To compare it in code, use `EntityReference.WithoutNamespace(name)`.

Choose this before the first log is written: logs that are already in the table keep the name they have. Two classes with the same name in different namespaces then share one history.

## Choose what is logged

Every class with `IEntity` is logged. It asks for one property: `Guid Id`. Mark the special fields, and what you don't want logged:

```csharp
public class Customer : IEntity
{
    public Guid Id { get; set; }
    public string? Name { get; set; }

    [NotLogged]
    public string? Phone { get; set; }

    [DeletionMark]
    public bool IsDeleted { get; set; }
}

[NotLogged]
public class Session : IEntity
{
    public Guid Id { get; set; }
}
```

| Attribute | Goes on | What it does |
|---|---|---|
| `[NotLogged]` | a class or a property | Leaves it out of the logs. Use it for passwords and personal data. |
| `[DeletionMark]` | a `bool` | Logs a change from `false` to `true` as a delete, for entities that stay in the database. |
| `[Parent]` | the foreign key to the parent | Makes changes part of the history of the parent. |

**Entity classes in a project without Entity Framework:** add the package `EFCore.EntityHistory.Abstractions` there. It has `IEntity` and the three attributes, in the same namespace, and no dependencies. `EFCore.EntityHistory` brings it along, so a project with that package needs nothing extra.

**About `[Parent]`:** Entity Framework has to know the relation, and the key has to point to the primary key of the parent. A list or a reference between the classes is enough, like `Lines` in the quick start. Without one, configure it in `OnModelCreating`:

```csharp
modelBuilder.Entity<OrderLine>().HasOne<Order>().WithMany().HasForeignKey(line => line.OrderId);
```

A `[Parent]` without such a relation is a mistake in the model, so every logged save is refused until it is fixed, also a save of other entities. The message names each class and property that needs one. Only a `[Parent]` that a save can follow is checked: one on a logged class, or on a class above a logged one. On a class that is never logged, like one with `[NotLogged]`, it does nothing and stops nothing.

Parents are followed to the top: a note on an order line is part of the history of the order.

**About `Id`:** set it yourself, or leave it to Entity Framework, which fills it in at `context.Add`. An ID that the database makes, like with `NEWID()`, isn't known in time, so such a save is refused. The same goes for a new parent with such an ID, like an `int` that counts up: save the parent first.

## Say who makes the changes

Each scope has one `UnitOfWork`, which says more about the changes made in it. In a web application, every request is a scope. Get it like any other service, for example through a constructor.

Code that has only the context, like a repository, asks the context for it:

```csharp
var unitOfWork = context.GetUnitOfWork();
```

That gives the unit of work of the scope of the context, or the one you gave to `UseEntityHistory`. A context that isn't logged gives an `InvalidOperationException`.

Does the code also run on a context that isn't logged, like one in a unit test? Then ask with `FindUnitOfWork()`, which gives `null` there:

```csharp
using (context.FindUnitOfWork()?.PauseLogging("Large import"))
{
    await context.SaveChangesAsync();
}
```

### The actor

The actor is `Anonymous` until you say who it is. In a web application, say it once, where you register the library:

```csharp
builder.Services.AddHttpContextAccessor();
builder.Services.AddEntityHistory<ShopContext>(options =>
    options.Actor = services => services.GetRequiredService<IHttpContextAccessor>().HttpContext?.User.Identity?.Name);
```

The library asks for the actor at each save, from the services of the scope that saves. So it gets the user as the endpoint sees it, wherever that user was signed in. When there is none, the actor stays `Anonymous`.

An actor that you set yourself wins: `unitOfWork.Actor = "Ann";`. That is also the other way to do it for every web request, with a middleware in `Program.cs`, after `app.UseAuthentication()` and `app.UseAuthorization()` if you have those lines:

```csharp
app.Use((http, next) =>
{
    if (http.User.Identity?.Name is { } name)
    {
        http.RequestServices.GetRequiredService<UnitOfWork>().Actor = name;
    }

    return next(http);
});
```

Don't put it between those two lines. An endpoint can ask for another way to sign in than the default one, and then the user is only known after `app.UseAuthorization()`.

A background job makes its own scope, and gets both services from it:

```csharp
public class NightlyJob(IServiceScopeFactory scopes) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<UnitOfWork>().Actor = "Nightly job";

        var context = scope.ServiceProvider.GetRequiredService<ShopContext>();
        // change entities here
        await context.SaveChangesAsync(stoppingToken);
    }
}
```

### The subject

Sometimes an entity without a parent changes as part of work on another one, like a gift card that pays for an order. Name that other entity, and the change becomes part of its history too:

```csharp
unitOfWork.Subject = EntityReference.To<Order>(order.Id);
```

For a new entity, do this after `context.Add(order)`, because it has no ID before that. The subject is only used for entities whose class has no `[Parent]`.

### Pausing

For saves that aren't worth logging, like a large import:

```csharp
using (unitOfWork.PauseLogging("Large import"))
{
    await context.SaveChangesAsync();
}
```

That pauses the whole save. To leave out one class and log the rest of the same save, name the class:

```csharp
using (unitOfWork.PauseLogging<CartItem>("A cart is no history"))
{
    await context.SaveChangesAsync(); // removes cart items and changes the order: only the order is logged
}
```

It also holds for classes derived from the one you name. Does a class never need logs? Then give it `[NotLogged]` instead.

## Read the logs

```csharp
var latest = DateTime.UtcNow;

// All logs
var page = await context.GetLogsAsync(latest, page: 1, pageSize: 50);

// The history of one order, with its lines
var history = await context.GetLogsAsync(latest, page: 1, pageSize: 50, EntityReference.To<Order>(orderId));
```

You get the logs from new to old in `page.Logs`. Keep `latest` the same while someone goes through the pages, so new logs don't shift them. `page.Newest` is the moment of the newest of all logs, or `null` when there are none. When it is later than `latest`, there are newer changes.

**The library doesn't check who sees the logs.** They can hold sensitive values, so protect the page that shows them.

A `Log` has:

| Property | What it is |
|---|---|
| `Id` | The ID of the log |
| `EntityType`, `EntityId` | The entity that changed: its class name with namespace, and its ID as text |
| `RootEntityType`, `RootEntityId` | The entity whose history the log is part of. The same as above for an entity without a parent. |
| `ChangeType` | `Create`, `Update` or `Delete` |
| `Change` | What changed, as JSON |
| `Timestamp` | When, in UTC |
| `Actor` | Who made the change |
| `UnitOfWorkId` | The same for all logs of one scope |

`Change` depends on the change type:

| Change type | Content | Example |
|---|---|---|
| `Create`, `Delete` | The filled-in fields | `{"Comment":"Call first","Total":12.5}` |
| `Update` | The changed fields, each with its old and new value | `{"Comment":["Call first","Ring the bell"]}` |

**An empty field is never written,** not as `null` either. A create or delete leaves it out, and an update shows it like this:

| What happened to the field | In the update | Example |
|---|---|---|
| It had a value and got another | `[old, new]` | `{"Comment":["Call first","Ring the bell"]}` |
| It was empty and got a value | `[new]` | `{"Comment":["Call first"]}` |
| It had a value and was emptied | `[old, 0, 0]` | `{"Comment":["Call first",0,0]}` |

This is the format of [JsonDiffPatch](https://github.com/benjamine/jsondiffpatch), so its tools can show or undo an update. Start from the JSON of the create, and apply the updates in order. Values are written as the database keeps them. A field of a complex property is named like `Address.City`.

**A text is always written in full,** however long it is: one changed word in a text of 20,000 characters makes a log with both texts, so 40,000 characters. The library doesn't write the text patches (`["@@ … @@",0,2]`) that JsonDiffPatch can make for long texts.

Version 0.1.0 wrote `[null, new]` and `[old, null]` for the last two rows. Logs made with it keep that form.

For other questions, query the logs yourself. `ForEntity` and `NewestFirst` are the filter and the order of `GetLogsAsync`, to combine with your own:

```csharp
// What Ann did to one order and its lines, from new to old
var byAnn = await context.Set<Log>().AsNoTracking()
    .ForEntity(EntityReference.To<Order>(orderId))
    .Where(log => log.Actor == "Ann")
    .NewestFirst()
    .ToListAsync();
```

## Delete logs

A save can't remove logs. To delete them, for a privacy request or because they are old, use a bulk delete:

```csharp
var limit = DateTime.UtcNow.AddYears(-2);
await context.Set<Log>().Where(log => log.Timestamp < limit).ExecuteDeleteAsync();
```

## Test your own code

Everything in this section works without the services of your application, and with the in-memory provider of Entity Framework (`Microsoft.EntityFrameworkCore.InMemory`).

### A context that logs

Make a unit of work, and name it in the options of the context:

```csharp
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
```

Give the unit of work to the code you test where it asks for one. `Assert` is from xUnit; use what your test framework has.

In the application itself, keep `AddEntityHistory<ShopContext>()`. It gives every scope its own unit of work, which `UseEntityHistory` leaves to you.

### Logs to read

To test a page or a query that reads logs, make the logs you need with `TestLog`, and save them like entities:

```csharp
using EFCore.EntityHistory.Testing;

var order = EntityReference.To<Order>(orderId);
var noon = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

context.AddRange(
    TestLog.Create(order, timestamp: noon, actor: "Ann"),
    TestLog.Create(order, ChangeType.Update, """{"Comment":["Call first"]}""", noon.AddHours(1), "Bob"));
await context.SaveChangesAsync();
```

Only `entity` is needed. The rest gets a value that a real log could have: a create with the change `{}`, made now by `Anonymous`, with the entity as its own root. This works on a context that logs and on one that doesn't.

Does your table have [rows from before the library](#rows-from-before-the-library)? Make such a log with `actor: null` and `root: TestLog.NoRoot`:

```csharp
context.Add(TestLog.Create(order, actor: null, root: TestLog.NoRoot));
```

## What isn't logged

- **Bulk updates and plain SQL:** `ExecuteUpdate`, `ExecuteDelete`, `ExecuteSql` and anything else that changes the database without a save.
- **Entities that weren't loaded:** after `context.Update(entity)` with an entity that didn't come from this context, Entity Framework doesn't know the old values, so no field counts as changed. Load the entity first, then change it.
- **Children that the database removes itself** together with their parent, because they weren't loaded.
- **Lists,** like the bytes of a file.
- **Owned types,** because they are entities without `IEntity`. Use a complex property instead.
- **Values that the database makes during the save,** like a default, an identity or a computed column.
- **Contexts you make with `new`** instead of getting them from the services, unless you give their options `UseEntityHistory`. See [Test your own code](#test-your-own-code).

## Good to know

- **`AddDbContextPool` doesn't work.** Contexts in a pool share their options, so they can't have the unit of work of their own scope. Getting such a context gives an error, because otherwise all scopes would share one actor. Use `AddDbContext`.
- **`AddDbContextFactory` has to be scoped:** `AddDbContextFactory<ShopContext>(options => ..., ServiceLifetime.Scoped)`.
- **`SaveChanges` returns a higher number,** because the logs count too.
- **A save that fails or is cancelled leaves no logs in the context.** They are made again when you save again. One case is different: an interceptor of your own that runs after the library and throws in `SavingChanges`. Entity Framework tells nobody about that, so the logs of that save stay in the change tracker as new entities until the next save of that context, which drops them and makes them again. They are never written twice. It doesn't happen with interceptors that run before the library, which is the order of [Add it to your application](#add-it-to-your-application).
- **`Timestamp` is read with the kind UTC,** so JSON gets a `Z` at the end: `2026-07-01T12:00:00Z`. Did your application read the table before, without the `Z`? Take the conversion off after `AddEntityHistory()` to keep what it sends the same: `modelBuilder.Entity<Log>().Property(l => l.Timestamp).HasConversion((ValueConverter?)null);`. Give `GetLogsAsync` its `latest` in UTC then, because a local time is no longer converted.
- **Renaming or moving a class** doesn't change its older logs: they keep the old name. Read those with `new EntityReference("Shop.Old.Order", id.ToString())`.

## Release notes

What changed in each version, and what to check before you upgrade, is in [CHANGELOG.md](https://github.com/IlianSchokkaert/EFCore.EntityHistory/blob/main/CHANGELOG.md).

## Questions and problems

Open an issue in the GitHub repository. For a problem, add the code of the entity and the save that shows it.

To run the tests, you need SQL Server LocalDB (`MSSQLLocalDB`). `dotnet test` makes its own database and removes it afterwards.

## License

[MIT](https://licenses.nuget.org/MIT)
