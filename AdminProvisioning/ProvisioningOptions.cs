using System.Text.RegularExpressions;
using Npgsql;

namespace AdminProvisioning;

internal sealed record ProvisioningOptions(string Environment, string Server, string Database, string UserId,
    bool DryRun, bool AllowProduction)
{
    internal const string ConnectionVariable = "CDB_ADMIN_POSTGRES_CONNECTION";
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

        var pg = new NpgsqlConnectionStringBuilder(connectionString);
        if (!string.Equals(pg.Database, Database, StringComparison.Ordinal) || pg.Host is null ||
            pg.NoResetOnClose || pg.Multiplexing || !string.IsNullOrEmpty(pg.Options))
            return null;

        if (Production)
        {
            // The project ref is carried by the pooler's routing username; its host may be shared.
            if (!AllowProduction || !Regex.IsMatch(Server, @"\A[a-z0-9]{20}\z") ||
                !Regex.IsMatch(pg.Host, @"\A[a-zA-Z0-9-]+\.pooler\.supabase\.com\z") ||
                pg.Port != 5432 || pg.SslMode != SslMode.VerifyFull ||
                !Regex.IsMatch(pg.Username ?? "", $@"\A[a-zA-Z_][a-zA-Z0-9_]*\.{Server}\z"))
                return null;
        }
        else if (Server != "127.0.0.1" || pg.Host != Server)
            return null;

        pg.Timeout = 5;
        pg.Enlist = false;
        pg.PersistSecurityInfo = false;

        return pg.ConnectionString;
    }

    internal bool MatchesDatabase(string database, string sessionUser, string configuredUser) =>
        string.Equals(Database, database, StringComparison.Ordinal) &&
        (Production ? sessionUser + "." + Server == configuredUser : sessionUser == configuredUser);

    internal bool MatchesHost(string? host) => Production
        ? host is not null && Regex.IsMatch(host, @"\A[a-zA-Z0-9-]+\.pooler\.supabase\.com\z")
        : host == "127.0.0.1" && host == Server;
    internal string Challenge => $"CONFIRM {Environment} {Server}/{Database} {UserId}";

    internal static bool IsIdentifier(string? value) => value is not null &&
        Regex.IsMatch(value, @"\A[A-Za-z0-9_][A-Za-z0-9_.-]{0,127}\z", RegexOptions.CultureInvariant);
}
