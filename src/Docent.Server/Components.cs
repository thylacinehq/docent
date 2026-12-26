using Docent.Core;

namespace Docent.Server;

/// <summary>The catalog, and the real objects it left out (queries on those are rejected).</summary>
public sealed record LoadedCatalog(ICatalog Catalog, IReadOnlyList<(TableName Name, string Reason)> Excluded);

/// <summary>The gate and database parts, so the CLI can run against fakes.</summary>
public sealed record Components(
    IQueryGate Gate,
    IResultMasker Masker,
    Func<string, Policy, IPreflight> Preflight,
    Func<string, CancellationToken, Task<LoadedCatalog>> LoadCatalog,
    Func<string, IQueryRunner> Runner,
    Func<string, string, IReadOnlyList<string>, Policy, string> LoginScript,
    IReadOnlyCollection<string> PiiPacks);
