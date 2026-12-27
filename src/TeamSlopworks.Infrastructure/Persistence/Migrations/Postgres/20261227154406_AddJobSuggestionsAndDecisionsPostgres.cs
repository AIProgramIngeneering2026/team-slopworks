using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TeamSlopworks.Infrastructure.Persistence.Migrations.Postgres
{
    /// <inheritdoc />
    public partial class AddJobSuggestionsAndDecisionsPostgres : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "JobSuggestions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    JobId = table.Column<Guid>(type: "uuid", nullable: false),
                    AttemptNumber = table.Column<int>(type: "integer", nullable: false),
                    Action = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Reason = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: false),
                    EvidenceJson = table.Column<string>(type: "character varying(4096)", maxLength: 4096, nullable: false),
                    Confidence = table.Column<double>(type: "double precision", nullable: false),
                    CreatedAtUtc = table.Column<string>(type: "text", nullable: false),
                    AnalysisCorrelationId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true)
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
                    SuggestionId = table.Column<Guid>(type: "uuid", nullable: false),
                    JobId = table.Column<Guid>(type: "uuid", nullable: false),
                    Choice = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Comment = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    DecidedAtUtc = table.Column<string>(type: "text", nullable: false),
                    DecisionCorrelationId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true)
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
