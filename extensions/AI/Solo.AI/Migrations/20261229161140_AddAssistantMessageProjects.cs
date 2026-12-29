using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Solo.AI.Migrations
{
    /// <inheritdoc />
    public partial class AddAssistantMessageProjects : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid[]>(
                name: "ProjectIds",
                schema: "ext_mcp",
                table: "AssistantMessages",
                type: "uuid[]",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ProjectIds",
                schema: "ext_mcp",
                table: "AssistantMessages");
        }
    }
}
