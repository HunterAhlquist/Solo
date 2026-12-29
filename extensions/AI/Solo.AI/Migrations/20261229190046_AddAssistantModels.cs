using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Solo.AI.Migrations
{
    /// <inheritdoc />
    public partial class AddAssistantModels : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "AssistantModels",
                schema: "ext_mcp",
                columns: table => new
                {
                    Provider = table.Column<int>(type: "integer", nullable: false),
                    Address = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    Model = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Sees = table.Column<bool>(type: "boolean", nullable: false),
                    AskedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AssistantModels", x => new { x.Provider, x.Address, x.Model });
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "AssistantModels",
                schema: "ext_mcp");
        }
    }
}
