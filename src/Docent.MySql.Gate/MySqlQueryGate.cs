using Docent.Core;

namespace Docent.MySql.Gate;

/// <summary>
/// Decides whether SQL may run on MySQL. It reduces risk; it does not remove it.
/// The decision holds only if the connection uses utf8mb4 and MySqlQueryRunner.SqlMode. It was also written
/// with MariaDB's reading in mind, but the preflight refuses MariaDB.
/// </summary>
/// <param name="defaultSchema">
/// The database the connection is opened on, which is where the server looks up a bare table name.
/// Without it every table name must be written as database.table.
/// </param>
public sealed class MySqlQueryGate(string? defaultSchema = null) : IQueryGate
{
    private const int MaxSqlLength = 50_000;

    public GateDecision Check(string sql, Policy policy, ICatalog catalog)
    {
        // Parser and binder are recursive; a large stack plus the size limits keeps hostile input
        // from overflowing it, which would kill the process.
        GateDecision? decision = null;
        var thread = new Thread(() => decision = CheckSafely(sql, policy, catalog), 32 * 1024 * 1024);
        thread.Start();
        thread.Join();
        return decision ?? GateDecision.Reject("the query could not be checked");
    }

    private GateDecision CheckSafely(string sql, Policy policy, ICatalog catalog)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(sql)) return GateDecision.Reject("empty query");
            if (sql.Length > MaxSqlLength) return GateDecision.Reject("query is too long");

            var parser = new Parser(Lexer.Read(sql), view: false);
            var statement = parser.Statement();
            var traces = new ViewTraces();
            var binder = new Binder(policy.CoveringComputed(catalog), catalog, traces, defaultSchema);
            var outputs = binder.Statement(statement);
            var masked = outputs
                .Select((c, i) => c.Mask is null ? null : new MaskedOutput(i, c.Mask))
                .OfType<MaskedOutput>()
                .ToList();
            var freeText = outputs
                .Select((c, i) => c.Mask is null && c.Text is not null ? new MaskedOutput(i, c.Text, FreeText: true) : null)
                .OfType<MaskedOutput>()
                .ToList();
            return new GateDecision(true, null, binder.Tables.ToList(), masked)
            {
                FreeText = freeText,
                SortTies = binder.LabelGroups.Count == 0 && !traces.HiddenOrder
                    ? null : HiddenOrder(parser, statement.Body, binder.LabelGroups, outputs),
            };
        }
        catch (Rejected r)
        {
            return GateDecision.Reject(r.Message);
        }
        catch (Exception)
        {
            return GateDecision.Reject("the query could not be checked");
        }
    }

    /// <summary>
    /// Groups of a masked column, and rows of a union with a protected one, may come in an order that follows hidden
    /// values. The server can undo that for the rows it returns, only where nothing has yet turned the order into a
    /// value or a choice of rows. Groups must also be those of the outermost query.
    /// </summary>
    private static List<int> HiddenOrder(Parser parser, Query body, HashSet<Select> grouped, IReadOnlyList<Col> outputs)
    {
        var select = body as Select;
        if (parser.ChoosesByOrder || parser.JoinsRows || grouped.Any(g => !ReferenceEquals(g, select) || g.Rollup))
            throw new Rejected("grouping on a masked column (only in the outermost SELECT, without ROLLUP) and UNION ALL "
                + "over a protected column cannot be used with LIMIT, OVER or GROUP_CONCAT");

        // With * the positions of the outputs do not follow the select list.
        var listed = select is not null && select.Items.All(i => i.Star is null);

        int? Position(Expr item, string written)
        {
            if (item is Literal { Integer: { } text })
                return int.TryParse(text, out var at) && at >= 1 && at <= outputs.Count ? at - 1 : null;
            if (item is ColumnRef { Parts: [var only] })
                for (var i = 0; i < outputs.Count; i++)
                    if (string.Equals(outputs[i].Name, only, StringComparison.OrdinalIgnoreCase)) return i;
            for (var i = 0; listed && i < select!.Items.Count; i++)
                if (select.Items[i].Written == written) return i;
            return null;
        }

        // Stopping at the first item that is not selected is safe: it only puts more rows in the order of what
        // they show. With none at all the order asked for would be lost.
        var all = body.OrderBy.Select((item, i) => Position(item, body.OrderByWritten[i])).ToList();
        var known = all.TakeWhile(p => p is not null).Select(p => p!.Value).ToList();
        return all.Count > 0 && known.Count == 0
            ? throw new Rejected("when grouping on a masked column, or using UNION ALL over a protected one, the first "
                + "ORDER BY item must be a selected column or expression")
            : known;
    }
}
