using NlAddress.DbMigrator;

// Usage:
//   dotnet NlAddress.DbMigrator.dll --connection-string "<cs>" [--ensure-database]
//       [--writer-identity <uami-name>]...  [--reader-identity <uami-name>]...
// --app-identity is accepted as an alias of --writer-identity for older scripts.
// The connection string can also come from the ConnectionStrings__Sql environment variable.
// In Azure the migrator authenticates with "Authentication=Active Directory Default" (the pipeline's
// service connection or your `az login`), because the server is Entra-only.

string? Arg(string name)
{
    var i = Array.IndexOf(args, name);
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
}

List<string> Args(params string[] names) =>
    args.Select((a, i) => (a, i))
        .Where(x => names.Contains(x.a) && x.i + 1 < args.Length)
        .Select(x => args[x.i + 1])
        .ToList();

var connectionString = Arg("--connection-string") ?? Environment.GetEnvironmentVariable("ConnectionStrings__Sql");
if (string.IsNullOrWhiteSpace(connectionString))
{
    Console.Error.WriteLine("Missing --connection-string (or ConnectionStrings__Sql).");
    return 2;
}

var result = DatabaseMigrator.Run(
    connectionString,
    writerIdentities: Args("--writer-identity", "--app-identity"),
    readerIdentities: Args("--reader-identity"),
    ensureDatabase: args.Contains("--ensure-database"));

return result ? 0 : 1;
