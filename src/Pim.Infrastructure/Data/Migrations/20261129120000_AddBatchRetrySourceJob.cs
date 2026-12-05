using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pim.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Makes the database the single-winner authority for failed-slice retries. Legacy jobs keep
    /// a null source link; they cannot be retroactively deduplicated, but every retry created
    /// after this migration is limited to one child per source job.
    /// </summary>
    public partial class AddBatchRetrySourceJob : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "retry_source_job_id",
                table: "note_asr_batch_jobs",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_note_asr_batch_jobs_owner_id_retry_source_job_id",
                table: "note_asr_batch_jobs",
                columns: new[] { "owner_id", "retry_source_job_id" },
                unique: true,
                filter: "\"retry_source_job_id\" IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_note_asr_batch_jobs_owner_id_retry_source_job_id",
                table: "note_asr_batch_jobs");

            migrationBuilder.DropColumn(
                name: "retry_source_job_id",
                table: "note_asr_batch_jobs");
        }
    }
}
