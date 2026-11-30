using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace AdminProvisioning;

internal sealed record ProvisioningOptions(string Environment, string Server, string Database, string UserId,
    bool DryRun, bool AllowProduction)
{
    internal const string ConnectionVariable = "CDB_ADMIN_SQL_CONNECTION";
    internal const string EnvironmentVariable = "CDB_ADMIN_ENVIRONMENT";
    internal bool Production => Environment == "Production";

    internal static ProvisioningOptions? Parse(string[] args)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var flags = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Length; i++)
        {
            var option = args[i];
            if (option is "--dry-run" or "--allow-production")
            {
                if (!flags.Add(option))
                    return null;
            }
            else if (option is "--environment" or "--server" or "--database" or "--user")
            {
                if (++i >= args.Length || !IsIdentifier(args[i]) || !values.TryAdd(option, args[i]))
                    return null;
            }
            else
                return null;
        }

        if (!values.TryGetValue("--environment", out var environment) ||
            environment is not ("Development" or "Production") ||
            !values.TryGetValue("--server", out var server) ||
            !values.TryGetValue("--database", out var database) ||
            !values.TryGetValue("--user", out var user) ||
            flags.Contains("--allow-production") != (environment == "Production"))
            return null;

        return new(environment, server, database, user, flags.Contains("--dry-run"), flags.Contains("--allow-production"));
    }

    internal string? ValidateConnection(string? configuredEnvironment, string? connectionString)
    {
        if (configuredEnvironment != Environment || string.IsNullOrWhiteSpace(connectionString))
            return null;

        var sql = new SqlConnectionStringBuilder(connectionString);
        if (!string.Equals(sql.InitialCatalog, Database, StringComparison.Ordinal) ||
            !string.IsNullOrEmpty(sql.AttachDBFilename) || !string.IsNullOrEmpty(sql.FailoverPartner))
            return null;

        if (Production)
        {
            var expected = Server.EndsWith(".database.windows.net", StringComparison.OrdinalIgnoreCase)
                ? Server : Server + ".database.windows.net";
            if (!AllowProduction || !Regex.IsMatch(expected, @"\A[a-zA-Z0-9-]+\.database\.windows\.net\z") ||
                !(string.Equals(sql.DataSource, $"tcp:{expected},1433", StringComparison.OrdinalIgnoreCase) ||
                  string.Equals(sql.DataSource, expected, StringComparison.OrdinalIgnoreCase)) ||
                sql.TrustServerCertificate || sql.Encrypt == SqlConnectionEncryptOption.Optional ||
                !string.IsNullOrEmpty(sql.HostNameInCertificate) || !string.IsNullOrEmpty(sql.ServerCertificate))
                return null;
        }
        else if (!Regex.IsMatch(sql.DataSource, @"\Atcp:127\.0\.0\.1,[0-9]{1,5}\z",
                     RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            return null;

        sql.ConnectRetryCount = 0;
        sql.ConnectTimeout = 5;
        sql.Enlist = false;
        sql.PersistSecurityInfo = false;
        return sql.ConnectionString;
    }

    internal bool MatchesDatabase(string server, string database)
    {
        const string azureSuffix = ".database.windows.net";
        string Normalize(string name) => Production && name.EndsWith(azureSuffix, StringComparison.OrdinalIgnoreCase)
            ? name[..^azureSuffix.Length] : name;
        return string.Equals(Normalize(Server), Normalize(server), StringComparison.OrdinalIgnoreCase) &&
               string.Equals(Database, database, StringComparison.Ordinal);
    }

    internal string Challenge => $"CONFIRM {Environment} {Server}/{Database} {UserId}";

    internal static bool IsIdentifier(string? value) => value is not null &&
        Regex.IsMatch(value, @"\A[A-Za-z0-9_][A-Za-z0-9_.-]{0,127}\z", RegexOptions.CultureInvariant);
}
