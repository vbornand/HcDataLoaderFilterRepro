using GreenDonut;
using GreenDonut.Data;
using HotChocolate;
using HotChocolate.Execution;
using HotChocolate.Types;
using HotChocolate.Types.Pagination;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Repro;

// ---------------------------------------------------------------------------
// Minimal reproduction for a HotChocolate 16 / GreenDonut.Data issue:
//
// A paged + filtered child field backed by a batch-page DataLoader
// (`ToBatchPageAsync`, branched via `.With(pagingArguments, query)`) returns
// the SAME result for two aliases that use different `eq` filters, while an
// `in` filter on the same field returns the correct result.
//
// The two `eq` filters appear to collide onto the same DataLoader branch key,
// so the second alias serves the first alias's cached page.
// ---------------------------------------------------------------------------

public static class Program
{
    private const string Query = """
    {
      owners {
        id
        ip:   items(where: { status: { eq: IN_PROGRESS } }) { totalCount }
        td:   items(where: { status: { eq: TO_DO } })       { totalCount }
        tdin: items(where: { status: { in: TO_DO } })       { totalCount }
      }
    }
    """;

    public static async Task Main()
    {
        // Keep a single in-memory SQLite connection open for the app's lifetime.
        var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();

        var services = new ServiceCollection();
        services.AddDbContext<AppDbContext>(o => o.UseSqlite(connection));
        services
            .AddGraphQL()
            .AddHcDataLoaderFilterReproTypes()   // source-generated: Query, OwnerType, DataLoader

            .AddFiltering()
            .AddSorting();

        var provider = services.BuildServiceProvider();

        Seed(provider);

        var executor = await provider.GetRequestExecutorAsync();
        var result = await executor.ExecuteAsync(Query);

        Console.WriteLine(result.ToJson());
        Console.WriteLine();
        Console.WriteLine("Expected:  ip.totalCount = 2,  td.totalCount = 5,  tdin.totalCount = 5");
        Console.WriteLine("Bug:       td.totalCount == ip.totalCount (2) => the second `eq` alias reuses the first branch.");
    }

    private static void Seed(IServiceProvider provider)
    {
        using var scope = provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Database.EnsureCreated();

        var owner = new Owner { Name = "Owner A" };
        db.Owners.Add(owner);

        // 2 InProgress, 5 ToDo  ->  eq:IN_PROGRESS = 2, eq:TO_DO = 5
        for (var i = 0; i < 2; i++)
            db.Items.Add(new Item { Owner = owner, Status = ItemStatus.InProgress });
        for (var i = 0; i < 5; i++)
            db.Items.Add(new Item { Owner = owner, Status = ItemStatus.ToDo });

        db.SaveChanges();
    }
}

// ===========================================================================
// Model + EF Core
// ===========================================================================

public enum ItemStatus
{
    ToDo,
    InProgress,
    InQualityControl,
    Validated,
}

public class Owner
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public List<Item> Items { get; set; } = new();
}

public class Item
{
    public int Id { get; set; }
    public int OwnerId { get; set; }
    public Owner Owner { get; set; } = default!;
    public ItemStatus Status { get; set; }
}

public class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<Owner> Owners => Set<Owner>();
    public DbSet<Item> Items => Set<Item>();
}

// ===========================================================================
// GraphQL
// ===========================================================================

[QueryType]
public static class Query
{
    public static IQueryable<Owner> GetOwners(AppDbContext db) => db.Owners.OrderBy(o => o.Id);
}

[ObjectType<Owner>]
public static partial class OwnerType
{
    [UsePaging(IncludeTotalCount = true)]
    [UseFiltering]
    [UseSorting]
    public static async Task<Connection<Item>> GetItemsAsync(
        [Parent] Owner owner,
        QueryContext<Item> query,
        PagingArguments paging,
        IItemsByOwnerIdDataLoader itemsLoader,
        CancellationToken cancellationToken)
    {
        var page = await itemsLoader.With(paging, query).LoadAsync(owner.Id, cancellationToken)
                   ?? Page<Item>.Empty;

        return page.ToConnection();
    }
}

// ===========================================================================
// Batch-page DataLoader keyed by OwnerId (mirrors the real service).
// ===========================================================================

public static class ItemDataLoaders
{
    [DataLoader]
    public static async Task<Dictionary<int, Page<Item>>> GetItemsByOwnerIdAsync(
        IReadOnlyList<int> ownerIds,
        PagingArguments pageArgs,
        QueryContext<Item> query,
        AppDbContext db,
        CancellationToken cancellationToken)
    {
        return await db.Items
            .Where(i => ownerIds.Contains(i.OwnerId))
            .With(query, so => so.IfEmpty(o => o.AddAscending(x => x.Id)))
            .ToBatchPageAsync(x => x.OwnerId, pageArgs, cancellationToken);
    }
}
