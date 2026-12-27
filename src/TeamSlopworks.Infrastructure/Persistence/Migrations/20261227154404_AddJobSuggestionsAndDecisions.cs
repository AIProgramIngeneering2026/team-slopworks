using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TeamSlopworks.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddJobSuggestionsAndDecisions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "JobSuggestions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    JobId = table.Column<Guid>(type: "TEXT", nullable: false),
                    AttemptNumber = table.Column<int>(type: "INTEGER", nullable: false),
                    Action = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    Reason = table.Column<string>(type: "TEXT", maxLength: 1024, nullable: false),
                    EvidenceJson = table.Column<string>(type: "TEXT", maxLength: 4096, nullable: false),
                    Confidence = table.Column<double>(type: "REAL", nullable: false),
                    CreatedAtUtc = table.Column<string>(type: "TEXT", nullable: false),
                    AnalysisCorrelationId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_JobSuggestions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_JobSuggestions_Jobs_JobId",
                        column: x => x.JobId,
                        principalTable: "Jobs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "OperatorDecisions",
                columns: table => new
                {
                    SuggestionId = table.Column<Guid>(type: "TEXT", nullable: false),
                    JobId = table.Column<Guid>(type: "TEXT", nullable: false),
                    Choice = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    Comment = table.Column<string>(type: "TEXT", maxLength: 1000, nullable: false),
                    DecidedAtUtc = table.Column<string>(type: "TEXT", nullable: false),
                    DecisionCorrelationId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OperatorDecisions", x => x.SuggestionId);
                    table.ForeignKey(
                        name: "FK_OperatorDecisions_JobSuggestions_SuggestionId",
                        column: x => x.SuggestionId,
                        principalTable: "JobSuggestions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_JobSuggestions_JobId_AttemptNumber",
                table: "JobSuggestions",
                columns: new[] { "JobId", "AttemptNumber" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_OperatorDecisions_JobId",
                table: "OperatorDecisions",
                column: "JobId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "OperatorDecisions");

            migrationBuilder.DropTable(
                name: "JobSuggestions");
        }
    }
}
