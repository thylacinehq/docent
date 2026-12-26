namespace Docent.MySql.Gate.Tests;

public class LegitTests
{
    public static readonly (string Sql, int[] Masked)[] Queries =
    [
        ("SELECT 1", []),
        ("SELECT id, total FROM orders WHERE total > 10 AND status IN ('open', 'paid') ORDER BY total DESC LIMIT 10", []),
        ("SELECT id FROM erp.orders ORDER BY id LIMIT 5 OFFSET 10;", []),
        ("SELECT `id` FROM `erp`.`orders` ORDER BY 1 LIMIT 10, 5", []),
        ("SELECT * FROM orders", []),
        ("SELECT o.*, c.name FROM orders o JOIN customers c ON c.id = o.customer_id", []),
        ("SELECT id, pan, name, phone FROM customers", [1, 3]),
        ("SELECT pan AS tax_id FROM customers WHERE pan IS NOT NULL AND city = 'Kochi'", [0]),
        ("SELECT notes FROM customers WHERE id = 1", []),
        ("SELECT id, tax FROM v_contacts", [1]),
        ("SELECT id, total FROM v_orders", []),
        ("SELECT id FROM v_comp", []),
        ("SELECT t.x FROM (SELECT pan AS x FROM customers) t", [0]),
        ("WITH q AS (SELECT id, pan FROM customers) SELECT * FROM q", [1]),
        ("SELECT pan FROM customers UNION ALL SELECT name FROM employees", [0]),
        ("SELECT c.city, COUNT(*) AS n, SUM(o.total) AS total FROM customers c LEFT JOIN orders o ON o.customer_id = c.id "
         + "GROUP BY c.city HAVING SUM(o.total) > 100 ORDER BY total DESC, 1", []),
        ("SELECT status, COUNT(DISTINCT customer_id), AVG(total) FROM orders GROUP BY status WITH ROLLUP", []),
        ("SELECT DATE_FORMAT(placed, '%Y-%m') AS month, SUM(total) FROM orders "
         + "WHERE placed >= DATE_SUB(CURDATE(), INTERVAL 6 MONTH) GROUP BY month ORDER BY month", []),
        ("SELECT EXTRACT(YEAR FROM placed), TIMESTAMPDIFF(DAY, placed, NOW()), placed + INTERVAL 1 DAY FROM orders", []),
        ("SELECT id, RANK() OVER (PARTITION BY customer_id ORDER BY total DESC) r, "
         + "SUM(total) OVER (ORDER BY placed ROWS BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW) FROM orders", []),
        ("SELECT CASE WHEN total > 10 THEN 'big' ELSE 'small' END, IF(status = 'x', 1, 0), COALESCE(total, 0) FROM orders", []),
        ("SELECT CAST(total AS DECIMAL(10,2)), CAST(id AS CHAR), CONVERT(total, SIGNED), TRIM(BOTH ' ' FROM status), "
         + "SUBSTRING(status FROM 1 FOR 2), POSITION('a' IN status), LEFT(status, 1), LPAD(id, 6, '0') FROM orders", []),
        ("SELECT id FROM orders o WHERE EXISTS (SELECT * FROM customers c WHERE c.id = o.customer_id)", []),
        ("SELECT id FROM orders WHERE total > (SELECT AVG(total) FROM orders) AND id > ANY (SELECT id FROM employees) OR status LIKE 'a!_%' ESCAPE '!'", []),
        ("SELECT id FROM orders WHERE total BETWEEN 1 AND 5 AND status NOT LIKE 'x%' AND id NOT IN (1, 2) AND placed IS NOT NULL", []),
        ("SELECT GROUP_CONCAT(DISTINCT name ORDER BY name SEPARATOR ', ') FROM employees GROUP BY dept", []),
        ("SELECT name FROM customers WHERE name = 'O''Brien' OR city = 'കൊച്ചി'", []),
        ("(SELECT id FROM orders) UNION (SELECT id FROM employees) ORDER BY id", []),
    ];

    [Fact]
    public void Ordinary_report_queries_are_allowed()
    {
        var wrong = new List<string>();
        foreach (var (sql, masked) in Queries)
        {
            var d = Erp.Check(sql);
            if (!d.Allowed) wrong.Add($"{d.Reason}: {sql}");
            else if (!d.Masked.Select(m => m.Ordinal).SequenceEqual(masked))
                wrong.Add($"masked [{string.Join(",", d.Masked.Select(m => m.Ordinal))}]: {sql}");
        }
        Assert.True(wrong.Count == 0, string.Join('\n', wrong));
    }

    [Fact]
    public void Group_by_a_masked_column_is_opt_in()
    {
        var policy = Erp.Policy with { AllowGroupByMasked = true };
        Assert.True(Erp.Check("SELECT pan, COUNT(*) FROM customers GROUP BY pan", policy).Allowed);
        Assert.False(Erp.Check("SELECT COUNT(*) FROM customers GROUP BY pan", policy).Allowed);
        Assert.False(Erp.Check("SELECT pan, COUNT(*) FROM customers GROUP BY pan ORDER BY pan", policy).Allowed);
    }

    [Fact]
    public void Tables_read_are_reported()
    {
        var d = Erp.Check("SELECT id FROM v_orders");
        Assert.Equal(["erp.orders", "erp.v_orders"], d.Tables.Select(t => t.ToString()).Order());
    }
}
