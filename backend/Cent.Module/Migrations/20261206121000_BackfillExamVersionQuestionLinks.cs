using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Cent.Module.Migrations;

[DbContext(typeof(CentDbContext))]
[Migration("20261206121000_BackfillExamVersionQuestionLinks")]
public sealed class BackfillExamVersionQuestionLinks : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => Run(migrationBuilder, """
        DECLARE @versions TABLE (Id nvarchar(100) PRIMARY KEY, Payload nvarchar(max) NOT NULL);
        INSERT INTO @versions (Id, Payload)
        SELECT v.Id, v.DefinitionJson FROM dbo.cent_exam_versions v WITH (UPDLOCK,HOLDLOCK)
        WHERE v.Id LIKE 'custom-%' AND v.Title IS NULL;

        IF EXISTS (SELECT 1 FROM @versions WHERE ISJSON(Payload) <> 1)
            THROW 51000, 'A custom exam definition is invalid. No exams were changed.', 1;

        DECLARE @links TABLE (
            ExamVersionId nvarchar(100) NOT NULL,
            Position int NOT NULL,
            QuestionId uniqueidentifier NULL,
            LegacyQuestionJson nvarchar(max) NULL,
            PRIMARY KEY (ExamVersionId, Position)
        );
        INSERT INTO @links (ExamVersionId, Position, QuestionId, LegacyQuestionJson)
        SELECT v.Id, CONVERT(int, q.[key]), bank.Id,
            CASE WHEN bank.Id IS NULL THEN
                CASE WHEN q.[type] = 5 THEN q.value ELSE JSON_QUERY(v.Payload, CONCAT('$.questions[', q.[key], ']')) END
            END
        FROM @versions v
        CROSS APPLY OPENJSON(COALESCE(JSON_QUERY(v.Payload, '$.questionIds'), JSON_QUERY(v.Payload, '$.questions'), '[]')) q
        LEFT JOIN dbo.cent_questions bank WITH (HOLDLOCK) ON bank.Id = TRY_CONVERT(uniqueidentifier,
            CASE WHEN q.[type] = 1 THEN q.value
                ELSE JSON_VALUE(CASE WHEN q.[type] = 5 THEN q.value ELSE '{}' END, '$.bankQuestionId') END);

        IF EXISTS (SELECT 1 FROM @links WHERE QuestionId IS NULL AND LegacyQuestionJson IS NULL)
            THROW 51001, 'A custom exam references a missing bank question without a saved copy. No exams were changed.', 1;

        INSERT INTO dbo.cent_exam_version_questions (ExamVersionId, Position, QuestionId, LegacyQuestionJson)
        SELECT ExamVersionId, Position, QuestionId, LegacyQuestionJson FROM @links;
        IF @@ROWCOUNT <> (SELECT COUNT(*) FROM @links)
            THROW 51002, 'The question links could not be copied in full. No exams were changed.', 1;

        UPDATE v SET
            Title = COALESCE(JSON_VALUE(o.Payload, '$.label'), v.Id),
            ExamKind = JSON_VALUE(o.Payload, '$.template.kind'),
            DurationMinutes = TRY_CONVERT(int, JSON_VALUE(o.Payload, '$.durationMinutes')),
            SubscriptionOnly = CAST(CASE WHEN JSON_VALUE(o.Payload, '$.subscriptionOnly') = 'true' THEN 1 ELSE 0 END AS bit),
            StorePriceRial = COALESCE(v.StorePriceRial, TRY_CONVERT(bigint, JSON_VALUE(o.Payload, '$.priceRial')), 0),
            StoreDiscountPriceRial = CASE WHEN v.StorePriceRial IS NOT NULL THEN v.StoreDiscountPriceRial
                ELSE TRY_CONVERT(bigint, JSON_VALUE(o.Payload, '$.discountPriceRial')) END,
            DefinitionJson = JSON_MODIFY(JSON_MODIFY(JSON_MODIFY(JSON_MODIFY(JSON_MODIFY(JSON_MODIFY(JSON_MODIFY(
                o.Payload, '$.questionIds', NULL), '$.questions', NULL), '$.label', NULL), '$.durationMinutes', NULL),
                '$.subscriptionOnly', NULL), '$.priceRial', NULL), '$.discountPriceRial', NULL)
        FROM dbo.cent_exam_versions v JOIN @versions o ON o.Id = v.Id;

        UPDATE dbo.cent_exam_versions SET
            Title = JSON_VALUE(DefinitionJson, '$.label'),
            DurationMinutes = TRY_CONVERT(int, JSON_VALUE(DefinitionJson, '$.totalDurationSeconds')) / 60
        WHERE Id NOT LIKE 'custom-%' AND Status <> 'TEMPLATE' AND Title IS NULL;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => Run(migrationBuilder, """
        UPDATE v SET DefinitionJson = JSON_MODIFY(JSON_MODIFY(JSON_MODIFY(JSON_MODIFY(JSON_MODIFY(JSON_MODIFY(JSON_MODIFY(
                v.DefinitionJson, '$.label', v.Title), '$.durationMinutes', v.DurationMinutes),
                '$.priceRial', v.StorePriceRial), '$.discountPriceRial', v.StoreDiscountPriceRial),
                '$.subscriptionOnly', v.SubscriptionOnly),
                '$.questionIds', JSON_QUERY(CASE WHEN links.LegacyCount = 0 THEN CONCAT('[', links.Ids, ']') END)),
                '$.questions', JSON_QUERY(CASE WHEN links.LegacyCount > 0 THEN CONCAT('[', links.Snapshots, ']') END)),
            Title = NULL, ExamKind = NULL, DurationMinutes = NULL, SubscriptionOnly = NULL
        FROM dbo.cent_exam_versions v
        CROSS APPLY (
            SELECT COUNT(q.LegacyQuestionJson) AS LegacyCount,
                STRING_AGG(CONVERT(nvarchar(max), CONCAT('"', LOWER(CONVERT(varchar(36), q.QuestionId)), '"')), ',')
                    WITHIN GROUP (ORDER BY q.Position) AS Ids,
                STRING_AGG(COALESCE(q.LegacyQuestionJson, CONVERT(nvarchar(max),
                    CONCAT('{"id":"', LOWER(CONVERT(varchar(36), q.QuestionId)),
                        '","bankQuestionId":"', LOWER(CONVERT(varchar(36), q.QuestionId)), '"}'))), ',')
                    WITHIN GROUP (ORDER BY q.Position) AS Snapshots
            FROM dbo.cent_exam_version_questions q WHERE q.ExamVersionId = v.Id
        ) links
        WHERE v.Id LIKE 'custom-%' AND v.Title IS NOT NULL;

        DELETE FROM dbo.cent_exam_version_questions;
        """);

    private static void Run(MigrationBuilder builder, string sql) =>
        builder.Sql("EXEC(N'" + sql.Replace("'", "''") + "')");
}
