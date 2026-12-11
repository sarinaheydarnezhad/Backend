using Cent.Module;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.OpenApi;

var builder = WebApplication.CreateBuilder(new WebApplicationOptions {
    Args = args,
    EnvironmentName = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT") ?? Environments.Development
});
if (!builder.Environment.IsDevelopment())
    throw new InvalidOperationException("Cent.Preview is for local development. Deploy Flashcards.Api for the shared production backend.");

builder.WebHost.UseUrls(builder.Configuration["urls"] ?? "http://127.0.0.1:5108");
builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> {
    ["Cent:Enabled"] = "true",
    ["Cent:Payments:AllowDevelopmentMock"] = builder.Configuration["Cent:Payments:AllowDevelopmentMock"] ?? "true",
    ["Cent:ClientBaseUrl"] = builder.Configuration["Cent:ClientBaseUrl"] ?? "http://localhost:5173/cent-s",
    ["Cent:PublicApiBaseUrl"] = builder.Configuration["Cent:PublicApiBaseUrl"] ?? "http://127.0.0.1:5108"
});
builder.Logging.ClearProviders();
builder.Logging.AddConsole();
builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.Logging.AddFilter("Microsoft.Hosting.Lifetime", LogLevel.Information);
builder.Services.AddCentModule(builder.Configuration);
builder.Services.Configure<Microsoft.AspNetCore.RateLimiting.RateLimiterOptions>(PreviewRateLimits.Configure);

// Keep local data inside this checkout, independent of the shell's working directory.
var sourceDirectory = new DirectoryInfo(AppContext.BaseDirectory);
while (sourceDirectory is not null && !File.Exists(Path.Combine(sourceDirectory.FullName, "Cent.Preview.csproj")))
    sourceDirectory = sourceDirectory.Parent;
var dataDirectory = Path.Combine(sourceDirectory?.FullName ?? AppContext.BaseDirectory, "App_Data");
Directory.CreateDirectory(dataDirectory);
var databasePath = Path.Combine(dataDirectory, "preview.db");
var isolatedPath = builder.Configuration["isolated-database"];
if (isolatedPath is not null) {
    databasePath = Path.GetFullPath(isolatedPath);
    var allowed = Path.GetFullPath(Path.Combine(dataDirectory, "isolated")) + Path.DirectorySeparatorChar;
    if (!databasePath.StartsWith(allowed, StringComparison.OrdinalIgnoreCase) || File.Exists(databasePath))
        throw new InvalidOperationException("Use a new disposable database under Cent.Preview/App_Data/isolated. Existing files are never overwritten.");
    Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);
}
var connectionString = new SqliteConnectionStringBuilder { DataSource = databasePath }.ToString();
// Keep the framework's background key warmup inside the disposable preview as
// well; never inspect or write the user's shared Windows key ring.
builder.Services.AddDataProtection().PersistKeysToFileSystem(new DirectoryInfo(
    Path.Combine(Path.GetDirectoryName(databasePath)!, "preview-keys"))).UseEphemeralDataProtectionProvider();

// Optional, one-time online SQLite backup preserves an existing local preview without overwriting data.
var importPath = builder.Configuration["import-preview-db"];
if (!string.IsNullOrWhiteSpace(importPath)) {
    if (File.Exists(databasePath)) throw new InvalidOperationException("The destination preview database already exists; it will not be overwritten.");
    if (!File.Exists(importPath)) throw new FileNotFoundException("The preview database to import was not found.", importPath);
    using var source = new SqliteConnection(new SqliteConnectionStringBuilder {
        DataSource = Path.GetFullPath(importPath), Mode = SqliteOpenMode.ReadOnly
    }.ToString());
    using var destination = new SqliteConnection(connectionString);
    source.Open(); destination.Open(); source.BackupDatabase(destination);
}

builder.Services.RemoveAll<CentDbContext>();
builder.Services.RemoveAll<DbContextOptions<CentDbContext>>();
builder.Services.AddScoped<CentDbContext>(_ => new PreviewDb(new DbContextOptionsBuilder<CentDbContext>().UseSqlite(connectionString).Options));
builder.Services.AddOpenApi(options => {
    options.AddDocumentTransformer((document, _, _) => {
        document.Info.Title = "Cent Local Preview API";
        document.Components ??= new OpenApiComponents();
        document.Components.SecuritySchemes ??= new Dictionary<string, IOpenApiSecurityScheme>();
        document.Components.SecuritySchemes["CentSession"] = new OpenApiSecurityScheme {
            Type = SecuritySchemeType.Http,
            Scheme = "bearer",
            Description = "Sign in through the Cent SMS, password, or Google flow, then paste the returned Cent token here."
        };
        return Task.CompletedTask;
    });
    options.AddOperationTransformer((operation, context, _) => {
        if (context.Description.ActionDescriptor.EndpointMetadata.OfType<IAuthorizeData>().Any()) {
            operation.Security ??= [];
            operation.Security.Add(new OpenApiSecurityRequirement { [new OpenApiSecuritySchemeReference("CentSession", context.Document)] = [] });
        }
        return Task.CompletedTask;
    });
});

var app = builder.Build();
app.UseRouting();
app.UseCentModule();
app.UseAuthentication();
app.UseRateLimiter();
app.UseAuthorization();
app.MapCentModule();
app.MapOpenApi();
app.UseSwaggerUI(options => options.SwaggerEndpoint("/openapi/v1.json", "Cent API v1"));
using (var scope = app.Services.CreateScope()) {
    var db = scope.ServiceProvider.GetRequiredService<CentDbContext>();
    await db.Database.EnsureCreatedAsync();
    var attemptColumns = await db.Database.SqlQueryRaw<string>("SELECT name AS Value FROM pragma_table_info('cent_attempts')").ToListAsync();
    if (!attemptColumns.Contains("TimedDeadline")) {
        await using var timingUpgrade = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlRawAsync("""
            ALTER TABLE cent_attempts ADD COLUMN TimedDeadline INTEGER NULL;
            ALTER TABLE cent_attempts ADD COLUMN TimingLeaseUntil INTEGER NULL;
            ALTER TABLE cent_attempts ADD COLUMN TimingLeaseId TEXT NULL;
            """);
        await timingUpgrade.CommitAsync();
    }
    var mockColumns = await db.Database.SqlQueryRaw<string>("SELECT name AS Value FROM pragma_table_info('cent_mock_attempts')").ToListAsync();
    if (!mockColumns.Contains("PausedAt")) {
        await using var timingUpgrade = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlRawAsync("""
            ALTER TABLE cent_mock_attempts ADD COLUMN PausedAt INTEGER NULL;
            ALTER TABLE cent_mock_attempts ADD COLUMN PresenceUntil INTEGER NULL;
            ALTER TABLE cent_mock_attempts ADD COLUMN PresenceId TEXT NULL;
            """);
        await timingUpgrade.CommitAsync();
    }
    var releaseColumns = await db.Database.SqlQueryRaw<string>("SELECT name AS Value FROM pragma_table_info('cent_exam_content_releases')").ToListAsync();
    if (releaseColumns.Contains("ManifestJson")) {
        await using var releaseUpgrade = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TABLE cent_exam_release_questions (
                ReleaseId TEXT NOT NULL REFERENCES cent_exam_content_releases(Id) ON DELETE CASCADE,
                QuestionId TEXT NOT NULL REFERENCES cent_questions(Id),
                Position INTEGER NOT NULL,
                RevisionId TEXT NOT NULL,
                GroupRevisionId TEXT NULL,
                PassageRevisionId TEXT NULL,
                PRIMARY KEY (ReleaseId, QuestionId)
            );
            CREATE INDEX IX_cent_exam_release_questions_QuestionId ON cent_exam_release_questions (QuestionId);
            CREATE UNIQUE INDEX IX_cent_exam_release_questions_ReleaseId_Position ON cent_exam_release_questions (ReleaseId, Position);
            INSERT INTO cent_exam_release_questions
            SELECT r.Id, upper(json_extract(q.value, '$.questionId')), q.key, json_extract(q.value, '$.questionRevisionId'),
                json_extract(q.value, '$.groupRevisionId'), json_extract(q.value, '$.passageRevisionId')
            FROM cent_exam_content_releases r, json_each(r.ManifestJson, '$.questions') q;
            UPDATE cent_exam_content_releases SET ManifestJson = json_remove(ManifestJson, '$.questions', '$.examVersionId', '$.syllabusRevisionId');
            ALTER TABLE cent_exam_content_releases RENAME COLUMN ManifestJson TO SelectionJson;
            """);
        await releaseUpgrade.CommitAsync();
    }
    var documentColumns = await db.Database.SqlQueryRaw<string>("SELECT name AS Value FROM pragma_table_info('cent_documents')").ToListAsync();
    if (!documentColumns.Contains("OriginalFileHash"))
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE cent_documents ADD COLUMN OriginalFileHash TEXT NULL");
    if (!documentColumns.Contains("OriginalFileName"))
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE cent_documents ADD COLUMN OriginalFileName TEXT NULL");
    // EnsureCreated does not add tables to an existing preview database.
    await db.Database.ExecuteSqlRawAsync("""
        CREATE TABLE IF NOT EXISTS cent_diagnostic_guests (
            TokenHash TEXT NOT NULL PRIMARY KEY, Id TEXT NOT NULL, VersionId TEXT NOT NULL,
            CoursesJson TEXT NOT NULL, QuestionsJson TEXT NOT NULL, AnswersJson TEXT NULL,
            CreatedAt INTEGER NOT NULL, Deadline INTEGER NOT NULL, ExpiresAt INTEGER NOT NULL,
            SubmittedAt INTEGER NULL, ClaimedBy TEXT NULL
        );
        CREATE UNIQUE INDEX IF NOT EXISTS IX_cent_diagnostic_guests_Id ON cent_diagnostic_guests (Id);
        CREATE INDEX IF NOT EXISTS IX_cent_diagnostic_guests_ExpiresAt ON cent_diagnostic_guests (ExpiresAt);
        """);
    await db.Database.ExecuteSqlRawAsync("""
        CREATE TABLE IF NOT EXISTS cent_document_originals (
            DocumentId TEXT NOT NULL PRIMARY KEY REFERENCES cent_documents(Id) ON DELETE CASCADE,
            Bytes BLOB NOT NULL
        )
        """);
    await db.Database.ExecuteSqlRawAsync("""
        CREATE TABLE IF NOT EXISTS cent_training_samples (
            TrainingId TEXT NOT NULL PRIMARY KEY REFERENCES cent_trainings(Id) ON DELETE CASCADE,
            FileName TEXT NOT NULL,
            Bytes BLOB NOT NULL
        )
        """);
    await db.Database.ExecuteSqlRawAsync("CREATE TABLE IF NOT EXISTS cent_admin_settings (\"Key\" TEXT NOT NULL PRIMARY KEY, \"Value\" INTEGER NOT NULL)");
    var orderColumns = await db.Database.SqlQueryRaw<string>("SELECT name AS Value FROM pragma_table_info('cent_orders')").ToListAsync();
    if (!orderColumns.Contains("DiscountCodeId")) {
        await using var discountUpgrade = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TABLE cent_discount_codes (
                Id TEXT NOT NULL PRIMARY KEY, Code TEXT NOT NULL, Value INTEGER NOT NULL,
                Percentage INTEGER NOT NULL, UserLimit INTEGER NULL, ExpiresAtUtc TEXT NULL,
                DeactivatedAtUtc TEXT NULL
            );
            CREATE UNIQUE INDEX IX_cent_discount_codes_Code ON cent_discount_codes(Code);
            CREATE TABLE cent_discount_attempts (
                UserId TEXT NOT NULL PRIMARY KEY REFERENCES cent_users(Id) ON DELETE CASCADE,
                Failures INTEGER NOT NULL, WindowEndsAtUtc TEXT NOT NULL
            );
            ALTER TABLE cent_orders ADD COLUMN DiscountCodeId TEXT NULL REFERENCES cent_discount_codes(Id);
            CREATE UNIQUE INDEX IX_cent_orders_DiscountCodeId_UserId
                ON cent_orders(DiscountCodeId, UserId) WHERE DiscountCodeId IS NOT NULL;
            CREATE TABLE cent_subject_order_lines_with_discounts (
                OrderId TEXT NOT NULL REFERENCES cent_orders(Id), SubjectId TEXT NOT NULL,
                ProductId TEXT NOT NULL REFERENCES cent_products(Id), ContentReleaseId TEXT NOT NULL,
                ListRial INTEGER NOT NULL, DiscountRial INTEGER NOT NULL, PayableRial INTEGER NOT NULL,
                PRIMARY KEY (OrderId, SubjectId),
                CONSTRAINT CK_cent_subject_line_amount
                    CHECK (ListRial > 0 AND DiscountRial >= 0 AND PayableRial = ListRial - DiscountRial AND PayableRial >= 0)
            );
            INSERT INTO cent_subject_order_lines_with_discounts
                (OrderId, SubjectId, ProductId, ContentReleaseId, ListRial, DiscountRial, PayableRial)
            SELECT OrderId, SubjectId, ProductId, ContentReleaseId, ListRial, DiscountRial, PayableRial
                FROM cent_subject_order_lines;
            DROP TABLE cent_subject_order_lines;
            ALTER TABLE cent_subject_order_lines_with_discounts RENAME TO cent_subject_order_lines;
            CREATE INDEX IX_cent_subject_order_lines_ProductId ON cent_subject_order_lines(ProductId);
            """);
        await discountUpgrade.CommitAsync();
    }
    var packageColumns = await db.Database.SqlQueryRaw<string>("SELECT name AS Value FROM pragma_table_info('cent_recommended_bundles')").ToListAsync();
    if (packageColumns.Count > 0 && !packageColumns.Contains("ExamVersionIdsJson"))
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE cent_recommended_bundles ADD COLUMN ExamVersionIdsJson TEXT NULL");
    var examColumns = await db.Database.SqlQueryRaw<string>("SELECT name AS Value FROM pragma_table_info('cent_exam_versions')").ToListAsync();
    if (!examColumns.Contains("PackageOnly"))
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE cent_exam_versions ADD COLUMN PackageOnly INTEGER NOT NULL DEFAULT 0");
    if (!examColumns.Contains("StorePriceRial"))
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE cent_exam_versions ADD COLUMN StorePriceRial INTEGER NULL");
    if (!examColumns.Contains("StoreDiscountPriceRial"))
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE cent_exam_versions ADD COLUMN StoreDiscountPriceRial INTEGER NULL");
    if (!examColumns.Contains("Title"))
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE cent_exam_versions ADD COLUMN Title TEXT NULL");
    if (!examColumns.Contains("ExamKind"))
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE cent_exam_versions ADD COLUMN ExamKind TEXT NULL");
    if (!examColumns.Contains("DurationMinutes"))
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE cent_exam_versions ADD COLUMN DurationMinutes INTEGER NULL");
    if (!examColumns.Contains("SubscriptionOnly"))
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE cent_exam_versions ADD COLUMN SubscriptionOnly INTEGER NULL");
    if (!examColumns.Contains("TemplateRevision"))
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE cent_exam_versions ADD COLUMN TemplateRevision INTEGER NULL");
    await db.Database.ExecuteSqlRawAsync("""
        CREATE UNIQUE INDEX IF NOT EXISTS UX_cent_exam_versions_active_diagnostic
            ON cent_exam_versions(ExamKind)
            WHERE ExamKind = 'diagnostic' AND Status = 'PUBLISHED' AND AvailableForNewStarts = 1;
        CREATE TABLE IF NOT EXISTS cent_exam_version_sections (
            ExamVersionId TEXT NOT NULL REFERENCES cent_exam_versions(Id) ON DELETE CASCADE,
            Position INTEGER NOT NULL,
            SubjectId TEXT NOT NULL,
            DurationMinutes INTEGER NOT NULL,
            RequiredQuestionCount INTEGER NULL,
            Topic TEXT NULL,
            TopicId TEXT NULL,
            PRIMARY KEY (ExamVersionId, Position),
            CHECK (DurationMinutes > 0 AND (RequiredQuestionCount IS NULL OR RequiredQuestionCount > 0))
        );
        CREATE TABLE IF NOT EXISTS cent_exam_version_questions (
            ExamVersionId TEXT NOT NULL REFERENCES cent_exam_versions(Id) ON DELETE CASCADE,
            Position INTEGER NOT NULL,
            QuestionId TEXT NULL REFERENCES cent_questions(Id),
            LegacyQuestionJson TEXT NULL,
            PRIMARY KEY (ExamVersionId, Position),
            CHECK ((QuestionId IS NOT NULL AND LegacyQuestionJson IS NULL) OR
                   (QuestionId IS NULL AND LegacyQuestionJson IS NOT NULL))
        );
        CREATE INDEX IF NOT EXISTS IX_cent_exam_version_questions_QuestionId
            ON cent_exam_version_questions(QuestionId);
        CREATE TABLE IF NOT EXISTS cent_package_exam_attempts (
            Id TEXT NOT NULL PRIMARY KEY,
            OrderId TEXT NOT NULL REFERENCES cent_orders(Id),
            ExamVersionId TEXT NOT NULL REFERENCES cent_exam_versions(Id),
            ExpiresAtUtc TEXT NULL
        );
        CREATE UNIQUE INDEX IF NOT EXISTS IX_cent_package_exam_attempts_OrderId_ExamVersionId
            ON cent_package_exam_attempts(OrderId, ExamVersionId);
        CREATE INDEX IF NOT EXISTS IX_cent_package_exam_attempts_ExamVersionId
            ON cent_package_exam_attempts(ExamVersionId);
        """);
    if (builder.Configuration.GetValue<bool>("upgrade-google-auth"))
        await GoogleAuthUpgrade.Apply((PreviewDb)db, databasePath);
    if (builder.Configuration.GetValue<bool>("upgrade-sms-auth"))
        await SmsAuthUpgrade.Apply((PreviewDb)db, databasePath);
    var userColumns = await SmsAuthUpgrade.UserColumns((PreviewDb)db);
    if (!userColumns.Contains("Phone") || !userColumns.Contains("PhoneVerifiedAt"))
        throw new InvalidOperationException("Run --upgrade-sms-auth true to back up and upgrade this preview database.");
    if (builder.Configuration.GetValue<bool>("upgrade-curriculum"))
        await CurriculumUpgrade.Apply((PreviewDb)db, databasePath);
    // No automatic administrator or known password. Explicit disposable fixtures
    // are permitted only in a brand-new isolated development database.
    if (builder.Configuration.GetValue<bool>("admin-fixtures")) {
        if (isolatedPath is null) throw new InvalidOperationException("Admin fixtures require a new isolated database.");
        var fixtures = new List<object>();
        foreach (var role in CentAdminSecurity.Roles.Append("STUDENT")) {
            var user = new CentUser { Name = role == "STUDENT" ? "دانشجوی آزمایشی" : "مدیر آزمایشی", Email = role.ToLowerInvariant() + "@example.invalid", NormalizedEmail = role.ToUpperInvariant() + "@EXAMPLE.INVALID", Role = role, GoogleSubject = "DISPOSABLE-NOT-GOOGLE:" + Guid.NewGuid() };
            db.Users.Add(user);
            var token = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
            var expiresAt = DateTimeOffset.UtcNow.AddHours(4);
            db.Sessions.Add(new CentSession { UserId = user.Id, TokenHash = CentModule.Hash(token), ExpiresAt = expiresAt });
            fixtures.Add(new { role, user.Id, token, expiresAt });
        }
        await db.SaveChangesAsync();
        var fixtureOwner = await db.Users.SingleAsync(u => u.Role == "STUDENT");
        var fixtureTraining = new CentTraining { Title = "آموزش آزمایشی مدیریت", Description = "فقط داده ساختگی پایگاه جداگانه", Published = true };
        var fixturePlan = new CentProduct { Kind = "SUBSCRIPTION", Title = "اشتراک آزمایشی سی‌روزه", PriceRial = 1000000, DurationDays = 30, Active = false };
        db.Trainings.Add(fixtureTraining); db.Products.Add(fixturePlan); await db.SaveChangesAsync();
        for (var i = 0; i < 5; i++) {
            var paid = i < 4; var created = DateTimeOffset.UtcNow.AddDays(-i - 1);
            var order = new CentOrder { UserId = fixtureOwner.Id, ProductId = fixturePlan.Id, RequestId = Guid.NewGuid(), Title = fixturePlan.Title, Kind = "SUBSCRIPTION", DurationDays = 30, AmountRial = fixturePlan.PriceRial, Provider = "MOCK", Status = paid ? "PAID" : "PENDING", Reference = paid ? "DISPOSABLE-" + Guid.NewGuid() : null, CreatedAt = created, PaidAt = paid ? created : null };
            db.Orders.Add(order);
            if (paid) {
                var starts = i == 1 ? created.AddDays(-60) : i == 2 ? created.AddDays(35) : created;
                db.Entitlements.Add(new CentEntitlement { UserId = fixtureOwner.Id, OrderId = order.Id, Kind = "SUBSCRIPTION", StartsAt = starts, ExpiresAt = starts.AddDays(30), RevokedAt = i == 3 ? created : null });
                db.PaymentEvents.Add(new() { OrderId = order.Id, Action = "FIXTURE_ONLY", Code = 0, CreatedAt = created });
            }
        }
        await db.SaveChangesAsync();
        await File.WriteAllTextAsync(Path.Combine(Path.GetDirectoryName(databasePath)!, "admin-fixtures.json"), System.Text.Json.JsonSerializer.Serialize(fixtures));
        Console.WriteLine("Disposable admin fixture sessions written beside isolated database; never use as identity verification evidence.");
    }
    if (builder.Configuration.GetValue<bool>("import-curriculum")) {
        // SQLite online backup includes WAL state. Verify the copy before an
        // existing local content store can enter the reviewed import transaction.
        using (var backupSource = new SqliteConnection(connectionString)) {
            backupSource.Open();
            using var existingContent = backupSource.CreateCommand();
            existingContent.CommandText = "SELECT COUNT(*) FROM cent_sources";
            if (Convert.ToInt32(existingContent.ExecuteScalar()) > 0) {
                var backupPath = databasePath + ".before-reviewed-" + DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmssfff") + ".bak";
                using (var destination = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = backupPath, Pooling = false }.ToString())) {
                    destination.Open(); backupSource.BackupDatabase(destination);
                    using var check = destination.CreateCommand(); check.CommandText = "PRAGMA integrity_check";
                    if (!string.Equals(Convert.ToString(check.ExecuteScalar()), "ok", StringComparison.Ordinal)) throw new InvalidOperationException("Local content backup failed integrity verification.");
                }
                var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(backupPath)));
                await File.WriteAllTextAsync(backupPath + ".sha256", digest);
                Console.WriteLine("Verified private local content backup: " + Path.GetFileName(backupPath));
            }
        }
        var report = await new CentCurriculumImporter(db).Import();
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(report));
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new { reviewedPackageHash = CentReviewedContent.Hash,
            sources = await db.Sources.CountAsync(), sections = await db.SourceSections.CountAsync(),
            exercises = await db.SourceExercises.CountAsync(), questions = await db.Questions.CountAsync() }));
    }
    if (builder.Configuration.GetValue<bool>("prepare-subject-offers")) await CentSubjectCatalog.PrepareOffers(db);
    if (builder.Configuration.GetValue<bool>("reviewed-reader-fixtures")) {
        if (isolatedPath is null) throw new InvalidOperationException("Reviewed reader fixtures require a new isolated database.");
        var ids = CentReviewedContent.Content.Changes.Where(c => c.Entity == "documents" && c.Before is null).Select(c => c.Id).ToArray();
        foreach (var document in await db.Documents.Where(d => ids.Contains(d.Id)).ToListAsync()) document.Published = true;
        await db.SaveChangesAsync();
    }
    if (builder.Configuration.GetValue<bool>("sandbox-subject-offers")) {
        var provider = scope.ServiceProvider.GetRequiredService<CentGateway>().Provider;
        if (isolatedPath is null || provider is not ("MOCK" or CentGateway.ZibalSandboxProvider))
            throw new InvalidOperationException("Sandbox offers require a new disposable database and a test payment gateway.");
        foreach (var offer in await db.Set<CentSubjectOffer>().ToListAsync()) {
            if (offer.PlansJson == "[]") offer.PlansJson = """[{"months":12,"priceRial":4900000,"salePriceRial":null}]""";
            offer.Available = true; offer.ReviewedAt = DateTimeOffset.UtcNow;
            offer.ReviewedBy = "LOCAL PAYMENT TEST ONLY; independent academic acceptance remains pending";
            (await db.Products.FindAsync(offer.ProductId))!.Active = true;
        }
        await db.SaveChangesAsync();
        Console.WriteLine("LOCAL SANDBOX: subject offers are for fake payments only; this is not academic or production acceptance.");
    }
}
// One-shot maintenance never needs to bind an HTTP port or leave upgrade flags
// on a long-running development server command line.
if (builder.Configuration.GetValue<bool>("exit-after-setup")) return;
await app.RunAsync();

public sealed class PreviewDb(DbContextOptions<CentDbContext> options) : CentDbContext(options)
{
    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        var converter = new ValueConverter<DateTimeOffset, long>(value => value.UtcTicks, value => new DateTimeOffset(value, TimeSpan.Zero));
        foreach (var property in builder.Model.GetEntityTypes().SelectMany(entity => entity.GetProperties()))
            if ((Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType) == typeof(DateTimeOffset))
                property.SetValueConverter(converter);
    }
}
