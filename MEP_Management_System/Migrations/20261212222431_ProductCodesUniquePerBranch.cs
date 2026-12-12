using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MEP_Management_System.Migrations
{
    public partial class ProductCodesUniquePerBranch : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "products_product_code_key",
                table: "products");

            migrationBuilder.CreateIndex(
                name: "products_branch_product_code_key",
                table: "products",
                columns: new[] { "BranchId", "product_code" },
                unique: true,
                filter: "\"BranchId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "products_unassigned_product_code_key",
                table: "products",
                column: "product_code",
                unique: true,
                filter: "\"BranchId\" IS NULL");
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "products_branch_product_code_key",
                table: "products");

            migrationBuilder.DropIndex(
                name: "products_unassigned_product_code_key",
                table: "products");

            migrationBuilder.CreateIndex(
                name: "products_product_code_key",
                table: "products",
                column: "product_code",
                unique: true);
        }
    }
}
