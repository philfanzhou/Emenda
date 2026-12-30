using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Emenda.Database;

[DbContext(typeof(MistakeDbContext)), Migration(MigrationId)]
public sealed class ReviewQueue : Migration
{
    internal const string MigrationId = "20261230010000_ReviewQueue";
    protected override void Up(MigrationBuilder builder) => builder.Sql(ReviewQueueSchema.Sql);
    protected override void Down(MigrationBuilder builder) => builder.Sql("""
        DO $$ BEGIN
            IF EXISTS (SELECT FROM review_task) OR EXISTS (SELECT FROM data_feedback) THEN
                RAISE EXCEPTION 'Feedback history must be retained';
            END IF;
        END $$;
        DROP TABLE data_feedback, review_task;
        """);
}
