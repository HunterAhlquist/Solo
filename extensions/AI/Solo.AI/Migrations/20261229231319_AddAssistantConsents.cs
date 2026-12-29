using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Solo.AI.Migrations
{
    /// <inheritdoc />
    public partial class AddAssistantConsents : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "IdKey",
                schema: "ext_mcp",
                table: "AssistantSettings",
                type: "uuid",
                nullable: false,
                defaultValueSql: "gen_random_uuid()");

            migrationBuilder.CreateTable(
                name: "AssistantConsents",
                schema: "ext_mcp",
                columns: table => new
                {
                    UserId = table.Column<Guid>(type: "uuid", nullable: false),
                    Notice = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Provider = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    AcceptedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AssistantConsents", x => new { x.UserId, x.Notice });
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "AssistantConsents",
                schema: "ext_mcp");

            migrationBuilder.DropColumn(
                name: "IdKey",
                schema: "ext_mcp",
                table: "AssistantSettings");
        }
    }
}
