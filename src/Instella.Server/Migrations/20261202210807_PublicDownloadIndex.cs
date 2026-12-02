using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Instella.Server.Migrations
{
    /// <inheritdoc />
    public partial class PublicDownloadIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "PublicDownloadIndex",
                table: "ServerSettings",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "PublicDownloadIndex",
                table: "ServerSettings");
        }
    }
}
