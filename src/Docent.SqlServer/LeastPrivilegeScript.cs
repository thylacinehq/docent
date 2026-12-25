using System.Text;

namespace Docent.SqlServer;

/// <summary>The script <c>docent init</c> prints: a login that can read the chosen schemas and nothing else.</summary>
public static class LeastPrivilegeScript
{
    public static string For(string database = "YourDatabase", string login = "docent_reader",
        IReadOnlyList<string>? schemas = null)
    {
        var db = Name(database);
        var user = Name(login);
        var script = new StringBuilder($"""
            -- Docent read-only login. Read it, set the password, then run it as an administrator.
            -- Afterwards run `docent check` to prove the login cannot write.
            USE [master];
            GO
            -- Replace CHANGE_ME. As written it fails the password policy on purpose.
            CREATE LOGIN {user} WITH PASSWORD = N'CHANGE_ME', CHECK_POLICY = ON;
            GO
            USE {db};
            GO
            -- Docent requires dbo as the default schema, so a name without a schema means the same to both.
            CREATE USER {user} FOR LOGIN {user} WITH DEFAULT_SCHEMA = [dbo];
            GO
            -- Data: SELECT on these schemas only. No roles, no EXECUTE.

            """);
        foreach (var schema in schemas is { Count: > 0 } ? schemas : ["dbo"])
            script.AppendLine($"GRANT SELECT ON SCHEMA::{Name(schema)} TO {user};");
        script.Append($"""
            -- Metadata: lets Docent read view definitions and see which tables each view and synonym reads.
            GRANT VIEW DEFINITION TO {user};
            GRANT SELECT ON sys.sql_expression_dependencies TO {user};
            GO

            """);
        return script.ToString();
    }

    private static string Name(string identifier) => "[" + identifier.Replace("]", "]]") + "]";
}
