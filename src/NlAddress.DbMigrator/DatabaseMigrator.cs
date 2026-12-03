using System.Reflection;
using DbUp;
using DbUp.Engine.Output;
using DbUp.Helpers;

namespace NlAddress.DbMigrator;

public static class DatabaseMigrator
{
    private static readonly Assembly Scripts = typeof(DatabaseMigrator).Assembly;

    /// <summary>
    /// Applies versioned migrations (journaled in dbo.SchemaVersions), then the always-run grants:
    /// <paramref name="writerIdentities"/> get read/write + execute (the Function App),
    /// <paramref name="readerIdentities"/> get read-only access (the Web Apps).
    /// </summary>
    public static bool Run(
        string connectionString,
        IReadOnlyCollection<string>? writerIdentities = null,
        IReadOnlyCollection<string>? readerIdentities = null,
        bool ensureDatabase = false,
        IUpgradeLog? log = null)
    {
        log ??= new ConsoleUpgradeLog();

        if (ensureDatabase) EnsureDatabase.For.SqlDatabase(connectionString, log);

        var migrations = DeployChanges.To
            .SqlDatabase(connectionString)
            .WithScriptsEmbeddedInAssembly(Scripts, name => name.Contains(".Scripts.Migrations.", StringComparison.Ordinal))
            .WithTransactionPerScript()
            .LogTo(log)
            .Build()
            .PerformUpgrade();

        if (!migrations.Successful)
        {
            log.LogError("Migration failed: {0}", migrations.Error);
            return false;
        }

        var grants = (writerIdentities ?? []).Select(n => (Name: n, Script: "GrantWriterIdentity.sql"))
            .Concat((readerIdentities ?? []).Select(n => (Name: n, Script: "GrantReaderIdentity.sql")))
            .Where(g => !string.IsNullOrWhiteSpace(g.Name))
            .ToList();
        if (grants.Count == 0)
        {
            log.LogInformation("No --writer-identity/--reader-identity given; skipping managed identity grants.");
            return true;
        }

        foreach (var (name, script) in grants)
        {
            if (!IsSafeIdentityName(name))
            {
                log.LogError("Refusing identity name '{0}': only letters, digits and '-' are allowed.", name);
                return false;
            }

            var result = DeployChanges.To
                .SqlDatabase(connectionString)
                .WithScriptsEmbeddedInAssembly(Scripts, n => n.EndsWith(".Scripts.AlwaysRun." + script, StringComparison.Ordinal))
                .WithVariable("IdentityName", name)
                .JournalTo(new NullJournal())
                .LogTo(log)
                .Build()
                .PerformUpgrade();

            if (!result.Successful)
            {
                log.LogError("Grant script {0} for {1} failed: {2}", script, name, result.Error);
                return false;
            }
        }
        return true;
    }

    /// <summary>Identity names are substituted into T-SQL, so only Azure resource-name characters are accepted.</summary>
    public static bool IsSafeIdentityName(string name) =>
        name.Length is > 0 and <= 128 && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
}
