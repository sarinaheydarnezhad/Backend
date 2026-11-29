using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Cent.Module.Migrations;

[DbContext(typeof(CentDbContext))]
[Migration("20261129163000_PaidExamAttempts")]
public sealed class PaidExamAttempts : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropCheckConstraint("CK_cent_product_access", "cent_products");
        migrationBuilder.AddCheckConstraint("CK_cent_product_access", "cent_products",
            "([Kind] IN ('TRAINING', 'SUBJECT') AND [TrainingId] IS NOT NULL AND [DurationDays] IS NULL) OR ([Kind] = 'SUBSCRIPTION' AND [TrainingId] IS NULL AND [DurationDays] BETWEEN 1 AND 366) OR ([Kind] = 'EXAM_ATTEMPT' AND [TrainingId] IS NULL AND [DurationDays] IS NULL)");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("IF EXISTS (SELECT 1 FROM [cent_products] WHERE [Kind] = 'EXAM_ATTEMPT') THROW 51005, 'Paid exams are in use.', 1;");
        migrationBuilder.DropCheckConstraint("CK_cent_product_access", "cent_products");
        migrationBuilder.AddCheckConstraint("CK_cent_product_access", "cent_products",
            "([Kind] IN ('TRAINING', 'SUBJECT') AND [TrainingId] IS NOT NULL AND [DurationDays] IS NULL) OR ([Kind] = 'SUBSCRIPTION' AND [TrainingId] IS NULL AND [DurationDays] BETWEEN 1 AND 366)");
    }
}
