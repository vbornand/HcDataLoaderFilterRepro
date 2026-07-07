# HotChocolate 16 — batch-page DataLoader branches collide for distinct `eq` filters

> **Upstream issue:** [ChilliCream/graphql-platform#10060](https://github.com/ChilliCream/graphql-platform/issues/10060)

Minimal reproduction of a bug where a **paged + filtered** child field backed by a
batch-page DataLoader (`ToBatchPageAsync`, branched via `.With(pagingArguments, query)`)
returns the **same** result for two aliases that use different `eq` filter values.
An `in` filter on the same field returns the correct result.

## Versions

- HotChocolate 16.4.0 (`HotChocolate.Data`, `HotChocolate.Types.Analyzers`)
- GreenDonut.Data.EntityFramework 16.4.0
- .NET 10
- EF Core 10 (SQLite in-memory)

## Run

```bash
dotnet run -c Release
```

## Schema shape

- `Owner` → `items(where, order, first/after…): Connection<Item>`
- The `items` field is `[UsePaging]` + `[UseFiltering]` + `[UseSorting]` and resolves
  through a batch-page DataLoader keyed by `OwnerId`:

```csharp
[DataLoader]
public static Task<Dictionary<int, Page<Item>>> GetItemsByOwnerIdAsync(
    IReadOnlyList<int> ownerIds,
    PagingArguments pageArgs,
    QueryContext<Item> query,
    AppDbContext db,
    CancellationToken ct)
    => db.Items
        .Where(i => ownerIds.Contains(i.OwnerId))
        .With(query, so => so.IfEmpty(o => o.AddAscending(x => x.Id)))
        .ToBatchPageAsync(x => x.OwnerId, pageArgs, ct);
```

Seed: one owner with **2** `IN_PROGRESS` items and **5** `TO_DO` items.

## Query

```graphql
{
  owners {
    id
    ip:   items(where: { status: { eq: IN_PROGRESS } }) { totalCount }
    td:   items(where: { status: { eq: TO_DO } })       { totalCount }
    tdin: items(where: { status: { in: TO_DO } })       { totalCount }
  }
}
```

## Expected

```
ip.totalCount   = 2
td.totalCount   = 5
tdin.totalCount = 5
```

## Actual (bug)

```
ip.totalCount   = 2
td.totalCount   = 2   <-- reuses the `ip` branch
tdin.totalCount = 5
```

`td` (a distinct `eq` value) collides with `ip` and serves the first alias's cached
page. `tdin` (an `in` filter) gets its own branch and is correct.

## Analysis

The DataLoader branch key produced by `.With(pagingArguments, query)` does not
incorporate the *value* of an `eq` predicate: two `eq` filters that differ only by
their constant (here the enum value) map to the same branch, so the second field
resolves against the first field's already-resolved page. An `in` filter produces a
differently-shaped expression, so it lands on a separate branch and returns the
correct result.
