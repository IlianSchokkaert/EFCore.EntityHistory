# Release notes

## 0.2.0

This version comes from the first application that moved to the package. It fixes two bugs, changes how an update writes an empty field, and adds what that application had to work around.

### Check before you upgrade

- **An update writes an empty field in another way.** A field that gets its first value is now `["x"]`, and a field that is emptied is `["x",0,0]`. Version 0.1.0 wrote `[null,"x"]` and `["x",null]`. The new form is what JsonDiffPatch writes, so an update can be applied to the JSON of the create and undone again. Logs that are already in your table keep the old form. Code that reads `Change` has to know both.
- **A `[Parent]` without a relation stops every logged save,** not only a save of that class. The message names each class and property that is wrong. A model that is right isn't affected.
- **There are two packages now.** `EFCore.EntityHistory` depends on the new `EFCore.EntityHistory.Abstractions` and brings it along. You don't have to change anything, and an assembly that was built against 0.1.0 keeps working.
- **A new `Log` that you add to a context is saved.** Version 0.1.0 dropped it without a word. Make such a log with `TestLog.Create`.

### Fixed

- **A parent that isn't loaded was never found on the in-memory provider.** A note on an order line got the line as its root and not the order. SQL Server wasn't affected.
- **The logs of a failed save stayed in the change tracker** until the next save. They are now taken out when a save fails, also on a `DbUpdateConcurrencyException`, or is cancelled. One case is left, see "Good to know" in the README: an interceptor of your own that runs after the library and throws in `SavingChanges`.
- **The README placed the actor middleware too early.** Between `UseAuthentication` and `UseAuthorization`, an endpoint that asks for another way to sign in than the default one was logged as `Anonymous`. It belongs after `UseAuthorization`.

### New

- **The actor at registration.** `AddEntityHistory<ShopContext>(options => options.Actor = services => ...)` gives the actor from the services of the scope. It is asked at each save, so a web application needs no middleware for it. An actor that you set on the unit of work wins.
- **Testing your own code.** `UnitOfWork` has a public constructor, `UseEntityHistory(unitOfWork)` on the options of a context logs a context that you make with `new`, and `TestLog.Create` in `EFCore.EntityHistory.Testing` makes a log with the values you choose. The README has a section "Test your own code".
- **`EFCore.EntityHistory.Abstractions`.** `IEntity` and the three attributes, without dependencies, for a project that holds entity classes and doesn't use Entity Framework Core. The namespace is the same.
- **Type names without namespace.** `modelBuilder.AddEntityHistory(EntityTypeNames.WithoutNamespace)` keeps `Order` instead of `Shop.Sales.Order`. `EntityReference.To<Order>(id)` still finds the logs. `EntityReference.WithoutNamespace(name)` gives the short name in code.
- **Your own table.** Mapping the logs onto a table that you already have, with other column names and types, is now tested and in the README.
- **Pieces for your own queries.** `ForEntity(reference)` and `NewestFirst()` on `IQueryable<Log>` are the filter and the order of `GetLogsAsync`, to combine with filters of your own.
- **A pause for one class.** `unitOfWork.PauseLogging<CartItem>(reason)` leaves out the changes to that class, and to the classes derived from it, and logs the rest of the save.

## 0.1.0

The first version.
