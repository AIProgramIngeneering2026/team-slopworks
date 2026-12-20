using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TeamSlopworks.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddCreationCorrelationId : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "CreationCorrelationId",
                table: "Jobs",
                type: "TEXT",
                maxLength: 128,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "CreationCorrelationId",
                table: "Jobs");
        }
    }
}
