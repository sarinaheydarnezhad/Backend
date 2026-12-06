using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Cent.Module.Migrations;

[DbContext(typeof(CentDbContext))]
[Migration("20261206124000_BackfillExamVersionSections")]
public sealed class BackfillExamVersionSections : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => Run(migrationBuilder, """
        DECLARE @layouts TABLE (
            Id nvarchar(100) PRIMARY KEY,
            IsTemplate bit NOT NULL,
            Kind nvarchar(16) NOT NULL,
            TemplateRevision int NOT NULL,
            SectionsJson nvarchar(max) NOT NULL
        );
        INSERT INTO @layouts (Id, IsTemplate, Kind, TemplateRevision, SectionsJson)
        SELECT v.Id, 1, JSON_VALUE(v.DefinitionJson, '$.kind'), v.Revision, JSON_QUERY(v.DefinitionJson, '$.sections')
        FROM dbo.cent_exam_versions v WITH (UPDLOCK,HOLDLOCK)
        WHERE v.Id IN ('exam-template-diagnostic', 'exam-template-simulator') AND v.ExamKind IS NULL;

        INSERT INTO @layouts (Id, IsTemplate, Kind, TemplateRevision, SectionsJson)
        SELECT v.Id, 0, COALESCE(v.ExamKind, JSON_VALUE(v.DefinitionJson, '$.template.kind')),
            COALESCE(TRY_CONVERT(int, JSON_VALUE(v.DefinitionJson, '$.template.revision')), 0),
            JSON_QUERY(v.DefinitionJson, '$.template.sections')
        FROM dbo.cent_exam_versions v WITH (UPDLOCK,HOLDLOCK)
        WHERE v.Id LIKE 'custom-%' AND v.Title IS NOT NULL AND v.TemplateRevision IS NULL
            AND JSON_QUERY(v.DefinitionJson, '$.template') IS NOT NULL;

        IF EXISTS (SELECT 1 FROM @layouts WHERE Kind NOT IN ('diagnostic', 'simulator')
                OR NOT EXISTS (SELECT 1 FROM OPENJSON(SectionsJson)))
            THROW 51000, 'A saved exam layout is invalid. No sections were changed.', 1;

        INSERT INTO dbo.cent_exam_version_sections (ExamVersionId, Position, SubjectId, DurationMinutes, RequiredQuestionCount, Topic, TopicId)
        SELECT l.Id, CONVERT(int, item.[key]), section.SubjectId, section.DurationMinutes,
            CASE WHEN l.IsTemplate = 1 THEN section.RequiredQuestionCount END, section.Topic, section.TopicId
        FROM @layouts l CROSS APPLY OPENJSON(l.SectionsJson) item
        CROSS APPLY OPENJSON(item.value) WITH (
            SubjectId nvarchar(24) '$.subjectId',
            DurationMinutes int '$.durationMinutes',
            RequiredQuestionCount int '$.questionCount',
            Topic nvarchar(500) '$.topic',
            TopicId uniqueidentifier '$.topicId'
        ) section;

        IF EXISTS (SELECT 1 FROM @layouts l WHERE
            (SELECT COUNT(*) FROM OPENJSON(l.SectionsJson)) <>
            (SELECT COUNT(*) FROM dbo.cent_exam_version_sections s WHERE s.ExamVersionId = l.Id
                AND (l.IsTemplate = 0 OR s.RequiredQuestionCount IS NOT NULL)))
            THROW 51001, 'A saved exam layout could not be copied in full. No sections were changed.', 1;

        UPDATE v SET ExamKind = l.Kind,
            TemplateRevision = CASE WHEN l.IsTemplate = 0 THEN l.TemplateRevision END,
            DurationMinutes = NULL,
            DefinitionJson = CASE WHEN l.IsTemplate = 1 THEN N'{}'
                ELSE JSON_MODIFY(v.DefinitionJson, '$.template', NULL) END
        FROM dbo.cent_exam_versions v JOIN @layouts l ON l.Id = v.Id;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => Run(migrationBuilder, """
        UPDATE v SET
            DefinitionJson = CASE WHEN v.Status = 'TEMPLATE' THEN layout.Json
                ELSE JSON_MODIFY(v.DefinitionJson, '$.template', JSON_QUERY(layout.Json)) END,
            DurationMinutes = CASE WHEN v.Status = 'TEMPLATE' THEN NULL
                ELSE (SELECT SUM(s.DurationMinutes) FROM dbo.cent_exam_version_sections s WHERE s.ExamVersionId = v.Id) END,
            TemplateRevision = NULL,
            ExamKind = CASE WHEN v.Status = 'TEMPLATE' THEN NULL ELSE v.ExamKind END
        FROM dbo.cent_exam_versions v
        CROSS APPLY (
            SELECT v.ExamKind AS kind, COALESCE(v.TemplateRevision, v.Revision) AS revision,
                JSON_QUERY((
                    SELECT s.SubjectId AS subjectId, s.Topic AS topic, s.TopicId AS topicId, s.DurationMinutes AS durationMinutes,
                        COALESCE(s.RequiredQuestionCount, (
                            SELECT COUNT(*) FROM dbo.cent_exam_version_questions q
                            LEFT JOIN dbo.cent_questions b ON b.Id = q.QuestionId
                            WHERE q.ExamVersionId = v.Id
                                AND COALESCE(b.Subject, JSON_VALUE(q.LegacyQuestionJson, '$.subjectId')) = s.SubjectId
                        )) AS questionCount
                    FROM dbo.cent_exam_version_sections s WHERE s.ExamVersionId = v.Id
                    ORDER BY s.Position FOR JSON PATH, INCLUDE_NULL_VALUES
                )) AS sections FOR JSON PATH, WITHOUT_ARRAY_WRAPPER
        ) layout(Json)
        WHERE EXISTS (SELECT 1 FROM dbo.cent_exam_version_sections s WHERE s.ExamVersionId = v.Id);

        DELETE FROM dbo.cent_exam_version_sections;
        """);

    private static void Run(MigrationBuilder builder, string sql) =>
        builder.Sql("EXEC(N'" + sql.Replace("'", "''") + "')");
}
