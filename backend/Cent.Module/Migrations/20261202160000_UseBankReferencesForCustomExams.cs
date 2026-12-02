using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Cent.Module.Migrations;

[DbContext(typeof(CentDbContext))]
[Migration("20261202160000_UseBankReferencesForCustomExams")]
public sealed class UseBankReferencesForCustomExams : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        UPDATE v SET [DefinitionJson] = JSON_MODIFY(JSON_MODIFY(v.[DefinitionJson], '$.questions', NULL),
            '$.questionIds', JSON_QUERY(CONCAT('[', COALESCE(refs.QuestionIds, ''), ']')))
        FROM [dbo].[cent_exam_versions] v
        CROSS APPLY (
            SELECT COUNT(*) AS Total, COUNT(b.[Id]) AS Linked,
                STRING_AGG(CONVERT(nvarchar(max), CONCAT('"', LOWER(CONVERT(varchar(36), b.[Id])), '"')), ',')
                    WITHIN GROUP (ORDER BY TRY_CONVERT(int, q.[key])) AS QuestionIds
            FROM OPENJSON(v.[DefinitionJson], '$.questions') q
            LEFT JOIN [dbo].[cent_questions] b ON b.[Id] = TRY_CONVERT(uniqueidentifier, JSON_VALUE(q.[value], '$.bankQuestionId'))
        ) refs
        WHERE v.[Id] LIKE 'custom-%' AND JSON_QUERY(v.[DefinitionJson], '$.questions') IS NOT NULL
            AND JSON_QUERY(v.[DefinitionJson], '$.questionIds') IS NULL AND refs.Total = refs.Linked;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        THROW 51000, 'Question bank references cannot be rolled back to historical exam copies.', 1;
        """);
}
