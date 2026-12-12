using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RecipeSearch.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddAiAttemptQuota : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "AiAttemptQuotas",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false),
                    UtcDay = table.Column<DateOnly>(type: "date", nullable: false),
                    Attempts = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AiAttemptQuotas", x => x.Id);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "AiAttemptQuotas");
        }
    }
}
