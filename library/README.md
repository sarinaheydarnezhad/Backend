# Lerona Italian Library

The [catalog](production/catalog.json) and [Lesson 1 cards](production/espresso-a1-1.json) are separate from the EF migrations. The API reads the tree from SQL Server. Only the standalone importer writes catalog data.

## Content to confirm before release

The root names and the 25 named and 35 level-specific topic decks come from the v16 design. Its 12 categories overlap across goals. This draft uses one parent per topic and separates housing from daily life to reach 13. Confirm the parent assignments and the housing split against the approved catalog. The 60 topic decks are empty. They appear in browsing with activation disabled until populated.

The source is the Vocabulary sheet, rows 2–120, filtered by Espresso 1 and lesson 1. The 119 records include source page, entry number, original entry, and any editorial note. There are 52 notes requesting editorial checks. The workbook contains no pictures, picture links, phonetics, separate plurals or example translations. Verify the Persian spacing in the translation for *vicolo*.

Curated decks require Plus. The starter candidate endpoint returns up to 70 unique IDs for a goal and CEFR level. It prioritizes the goal's topic decks and fills from same-level books. It does not activate a deck or issue a starter entitlement. With this content, all A1 goals use the same book pool. A2, B1 and B2 need at least 70 eligible unique entries each, plus enough goal-specific coverage to personalize selection. The remaining lessons and topic decks need approved vocabulary.

## Verify locally

From the Backend directory, run the disposable SQLite integration test and check the SQL Server migration script.

```powershell
dotnet test backend/Flashcards.Tests --filter "FullyQualifiedName~Library_seed"
dotnet ef migrations has-pending-model-changes --project backend/Flashcards.Infrastructure --startup-project backend/Flashcards.Infrastructure
dotnet ef migrations script --idempotent --project backend/Flashcards.Infrastructure --startup-project backend/Flashcards.Infrastructure --output ..\LeronaLocal\flashcards-schema.sql
```

For the local SQLite host on this PC, run these commands from `C:\P\LeronaLocal`. The library uses a separate file named `library-dev.db`.

```powershell
dotnet run --no-restore -- --seed-library-dev
dotnet run --no-restore -- --library-dev
```

Check `http://127.0.0.1:5100/api/v1/library`. The expected first import is 23 collections, 61 decks and 119 cards. A second import adds zero rows. The new SQL Server migrations still need execution against a disposable SQL Server database before production.

## Add images or further lessons

The extractor uses Python with openpyxl and Pillow. Place the original PNG, JPEG or WebP files in a folder under the catalog directory, one per entry number, such as `1.png`. Use the source entry number rather than the worksheet row. Keep the original workbook and image files outside the application bundle.

```powershell
python scripts/import-espresso.py "$env:USERPROFILE\Downloads\Espresso_1_2_3_Vocabulary.xlsx" "Espresso 1" 1 library/production/espresso-a1-1.json --pictures library/production/espresso-a1-1-images
```

The extractor checks one-to-one matching, image validity, headers, source identifiers and required values. It preserves stable IDs based on book, lesson and entry number. The importer adds missing image bytes and MIME types to the Cards table and preserves existing images. Images are served through the authenticated card image endpoint for permitted active decks.

For another lesson, use a separate output file and add its deck to the catalog with a new permanent GUID, parent collection ID, level, sort order, access policy, file path and expected count. For topic decks, add a cards file to the existing deck entry. Mixed-level decks must specify the level on each card. Use the same JSON format with permanent card IDs. Keep edited files, test fixtures and development variants outside the production catalog.

## SQL Server deployment

For an existing Library, apply `LeronaCollectionImages` and rerun the importer below. The catalog contains 23 PNGs rendered from the v16 topic icons, goal icons and Espresso covers. The importer fills missing Collection images and preserves existing ones. The Images counter refers to card pictures. Verify the Collection pictures with `SELECT COUNT(*) FROM Collections WHERE Image IS NOT NULL` and check the Library tab in the updated app.

Run from the Backend directory using .NET 10 and the EF Core 10 CLI. First use a disposable SQL Server database, then repeat against the approved production database after reviewing the hierarchy and images. Set `ConnectionStrings__FlashcardsDb` from the target environment's secret store. The following commands target only the Flashcards context. Keep the name of the selected database explicit.

```powershell
$database = 'LeronaSeedDev'
$target = [System.Data.SqlClient.SqlConnectionStringBuilder]::new($env:ConnectionStrings__FlashcardsDb)
if ($target.InitialCatalog -ne $database) { throw 'Wrong database' }
dotnet ef database update --project backend/Flashcards.Infrastructure --startup-project backend/Flashcards.Infrastructure
if ($LASTEXITCODE) { throw 'Migration failed' }
dotnet run --project backend/Lerona.LibrarySeed -- --catalog library/production/catalog.json --database $database
if ($LASTEXITCODE) { throw 'Library import failed' }
```

For production, set `$database` to the actual production catalog name and use the matching production connection. Apply the migrations before serving the updated API. Use the importer separately after the schema succeeds. It reserves a dedicated archived owner for Library decks because Deck.UserId is required. It inserts in a serializable transaction, keeps existing records and rejects conflicting identities. Do not apply a CEnT migration or replace any existing user database.

Verify the counts, rerun the importer and check for zero additions. Verify Lesson 1 from the Library tab with a Plus test account, and confirm a free account receives HTTP 403 on activation. A review should appear in the account's sync feed and its checkpoint should survive removing and re-adding the deck.
