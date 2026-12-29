using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Solo.DesignDocs.Migrations
{
    /// <inheritdoc />
    public partial class ConceptArt : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ConceptArt",
                schema: "ext_design_docs",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    NoteId = table.Column<Guid>(type: "uuid", nullable: false),
                    VaultId = table.Column<Guid>(type: "uuid", nullable: false),
                    Title = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Path = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: false),
                    CurrentVersionId = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ConceptArt", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ConceptArt_Notes_NoteId_VaultId",
                        columns: x => new { x.NoteId, x.VaultId },
                        principalSchema: "ext_design_docs",
                        principalTable: "Notes",
                        principalColumns: new[] { "Id", "VaultId" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "ConceptArtVersions",
                schema: "ext_design_docs",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ArtId = table.Column<Guid>(type: "uuid", nullable: false),
                    SourceFileId = table.Column<Guid>(type: "uuid", nullable: false),
                    PreviewFileId = table.Column<Guid>(type: "uuid", nullable: true),
                    Name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    Size = table.Column<long>(type: "bigint", nullable: false),
                    Width = table.Column<int>(type: "integer", nullable: true),
                    Height = table.Column<int>(type: "integer", nullable: true),
                    IsConflict = table.Column<bool>(type: "boolean", nullable: false),
                    CreatedBy = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ConceptArtVersions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ConceptArtVersions_ConceptArt_ArtId",
                        column: x => x.ArtId,
                        principalSchema: "ext_design_docs",
                        principalTable: "ConceptArt",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ConceptArt_NoteId_VaultId",
                schema: "ext_design_docs",
                table: "ConceptArt",
                columns: new[] { "NoteId", "VaultId" });

            migrationBuilder.CreateIndex(
                name: "IX_ConceptArt_VaultId_Path",
                schema: "ext_design_docs",
                table: "ConceptArt",
                columns: new[] { "VaultId", "Path" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ConceptArtVersions_ArtId_CreatedAt",
                schema: "ext_design_docs",
                table: "ConceptArtVersions",
                columns: new[] { "ArtId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_ConceptArtVersions_PreviewFileId",
                schema: "ext_design_docs",
                table: "ConceptArtVersions",
                column: "PreviewFileId");

            migrationBuilder.CreateIndex(
                name: "IX_ConceptArtVersions_SourceFileId",
                schema: "ext_design_docs",
                table: "ConceptArtVersions",
                column: "SourceFileId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ConceptArtVersions",
                schema: "ext_design_docs");

            migrationBuilder.DropTable(
                name: "ConceptArt",
                schema: "ext_design_docs");
        }
    }
}
