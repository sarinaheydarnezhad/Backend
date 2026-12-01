using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Cent.Module.Migrations;

[DbContext(typeof(CentDbContext))]
[Migration("20261201090000_RetireStandaloneProducts")]
public sealed class RetireStandaloneProducts : Migration
{
    public const string RetireSql = """
        DELETE FROM [cent_products]
        WHERE [Kind] IN ('TRAINING', 'SUBSCRIPTION')
          AND NOT EXISTS (SELECT 1 FROM [cent_orders] WHERE [ProductId] = [cent_products].[Id])
          AND NOT EXISTS (SELECT 1 FROM [cent_subject_offers] WHERE [ProductId] = [cent_products].[Id])
          AND NOT EXISTS (SELECT 1 FROM [cent_subject_order_lines] WHERE [ProductId] = [cent_products].[Id]);

        UPDATE [cent_products] SET [Active] = 0 WHERE [Kind] IN ('TRAINING', 'SUBSCRIPTION');
        """;

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(RetireSql);
        migrationBuilder.AddCheckConstraint("CK_cent_product_sale_kind", "cent_products",
            "[Active] = 0 OR [Kind] IN ('SUBJECT', 'EXAM_ATTEMPT')");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropCheckConstraint("CK_cent_product_sale_kind", "cent_products");
    }
}
