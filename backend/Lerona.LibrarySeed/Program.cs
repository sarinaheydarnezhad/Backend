using Flashcards.Infrastructure.Persistence;
using Flashcards.Infrastructure.Library;
using Microsoft.EntityFrameworkCore;
using Microsoft.Data.SqlClient;

if (args is not ["--catalog", var file, "--database", var expectedDatabase])
    throw new ArgumentException("Supply --catalog <file> --database <database name>.");
var connection = new SqlConnectionStringBuilder(
    Environment.GetEnvironmentVariable("ConnectionStrings__FlashcardsDb") ??
    throw new InvalidOperationException("Set ConnectionStrings__FlashcardsDb explicitly."));
if (string.IsNullOrWhiteSpace(expectedDatabase) || connection.InitialCatalog != expectedDatabase)
    throw new InvalidOperationException("The selected database differs from the requested database.");
await using var db = new FlashcardsDbContext(new DbContextOptionsBuilder<FlashcardsDbContext>()
    .UseSqlServer(connection.ConnectionString).Options);
if ((await db.Database.GetPendingMigrationsAsync()).Any())
    throw new InvalidOperationException("Apply the Flashcards migrations before importing Library content.");
Console.WriteLine(await LibrarySeed.ImportAsync(db, file));
