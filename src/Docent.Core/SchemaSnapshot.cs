using System.Security.Cryptography;
using System.Text;

namespace Docent.Core;

/// <summary>What each object looked like, and what it reads through, when the catalog was loaded.</summary>
public sealed class SchemaSnapshot(
    IReadOnlyDictionary<TableName, string> shapes,
    IReadOnlyDictionary<TableName, IReadOnlyList<TableName>> reads)
{
    /// <summary>One value per object from its parts, which the caller must add in a stable order.</summary>
    public static Dictionary<TableName, string> Shapes(IEnumerable<(TableName Name, object?[] Parts)> rows) => rows
        .GroupBy(r => r.Name, r => r.Parts)
        .ToDictionary(g => g.Key, g => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            // Each value carries its length, so no two different lists can be written the same way.
            string.Concat(g.SelectMany(parts => parts)
                .Select(p => p is null or DBNull ? "-;" : $"{p.ToString()!.Length}:{p};"))))));

    /// <summary>The objects themselves and everything they read through.</summary>
    public IReadOnlyList<TableName> Behind(IReadOnlyList<TableName> tables) =>
        [.. tables.SelectMany(t => reads.GetValueOrDefault(t) ?? []).Concat(tables).Distinct()];

    /// <summary>False for an object that is gone, new or different.</summary>
    public bool Matches(IReadOnlyList<TableName> names, IReadOnlyDictionary<TableName, string> now) =>
        names.All(n => shapes.TryGetValue(n, out var then) && now.TryGetValue(n, out var current) && then == current);
}
