using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Loyalty.DataAccess.Migrations
{
    /// <inheritdoc />
    public partial class AddFestiveEffectsToTenantBranding : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "FestiveBaubles",
                table: "TenantBrandings",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "FestiveMusic",
                table: "TenantBrandings",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "FestiveMusicUrl",
                table: "TenantBrandings",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "FestivePlaque",
                table: "TenantBrandings",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "FestiveSnow",
                table: "TenantBrandings",
                type: "bit",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "FestiveBaubles",
                table: "TenantBrandings");

            migrationBuilder.DropColumn(
                name: "FestiveMusic",
                table: "TenantBrandings");

            migrationBuilder.DropColumn(
                name: "FestiveMusicUrl",
                table: "TenantBrandings");

            migrationBuilder.DropColumn(
                name: "FestivePlaque",
                table: "TenantBrandings");

            migrationBuilder.DropColumn(
                name: "FestiveSnow",
                table: "TenantBrandings");
        }
    }
}
