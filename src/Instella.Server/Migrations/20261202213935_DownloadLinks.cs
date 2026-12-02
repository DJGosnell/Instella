using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Instella.Server.Migrations
{
    /// <inheritdoc />
    public partial class DownloadLinks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "DownloadLinks",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Name = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    KeyHash = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    KeyProtected = table.Column<string>(type: "TEXT", maxLength: 1000, nullable: false),
                    KeyGeneration = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 1),
                    Alias = table.Column<string>(type: "TEXT", maxLength: 32, nullable: true),
                    Channel = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false, defaultValue: "stable"),
                    DisplayMode = table.Column<int>(type: "INTEGER", nullable: false),
                    PasswordGeneration = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 1),
                    PasswordHash = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                    ExpiresAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    IsRevoked = table.Column<bool>(type: "INTEGER", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DownloadLinks", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "PackageTags",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    PackageId = table.Column<long>(type: "INTEGER", nullable: false),
                    Name = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PackageTags", x => x.Id);
                    table.ForeignKey(
                        name: "FK_PackageTags_Packages_PackageId",
                        column: x => x.PackageId,
                        principalTable: "Packages",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "DownloadLinkTags",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    LinkId = table.Column<long>(type: "INTEGER", nullable: false),
                    Name = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DownloadLinkTags", x => x.Id);
                    table.ForeignKey(
                        name: "FK_DownloadLinkTags_DownloadLinks_LinkId",
                        column: x => x.LinkId,
                        principalTable: "DownloadLinks",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "RetiredDownloadLinkKeys",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    LinkId = table.Column<long>(type: "INTEGER", nullable: false),
                    KeyHash = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    RetiredAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RetiredDownloadLinkKeys", x => x.Id);
                    table.ForeignKey(
                        name: "FK_RetiredDownloadLinkKeys_DownloadLinks_LinkId",
                        column: x => x.LinkId,
                        principalTable: "DownloadLinks",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_DownloadLinks_Alias",
                table: "DownloadLinks",
                column: "Alias",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_DownloadLinks_KeyHash",
                table: "DownloadLinks",
                column: "KeyHash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_DownloadLinkTags_LinkId_Name",
                table: "DownloadLinkTags",
                columns: new[] { "LinkId", "Name" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PackageTags_Name",
                table: "PackageTags",
                column: "Name");

            migrationBuilder.CreateIndex(
                name: "IX_PackageTags_PackageId_Name",
                table: "PackageTags",
                columns: new[] { "PackageId", "Name" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_RetiredDownloadLinkKeys_KeyHash",
                table: "RetiredDownloadLinkKeys",
                column: "KeyHash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_RetiredDownloadLinkKeys_LinkId",
                table: "RetiredDownloadLinkKeys",
                column: "LinkId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "DownloadLinkTags");

            migrationBuilder.DropTable(
                name: "PackageTags");

            migrationBuilder.DropTable(
                name: "RetiredDownloadLinkKeys");

            migrationBuilder.DropTable(
                name: "DownloadLinks");
        }
    }
}
