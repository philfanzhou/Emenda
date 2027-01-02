using Emenda.Common.Database;
using System.Data;
using System.Data.Common;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging;

namespace Emenda.Database;

public static partial class DatabaseInitializer
{
    private const string Initial = "20260514051544_InitialCreate";
    private const string ProcessLog = "20260612030015_AddStudentIdToProcessLog";
    private const string Reanalyze = "20260626000000_AddReanalyzeJob";
    private const string RootCause = "20260929000001_RenameReviewCommentToRootCause";
    private const string Lease = "20260930000001_LeaseReanalyzeJobs";
    private const long UpgradeLockKey = 0x52554F59554D4953;

    // A supported history contains exactly the first N entries, each with a supported EF stamp.
    private static readonly string[] MigrationChain =
    [
        Initial,
        ProcessLog,
        Reanalyze,
        RootCause,
        Lease,
        SourceIntakeSchema.Migration,
        SourceTargetSchema.Migration,
        SourceReturnSchema.Migration,
        SourceHandoffSchema.Migration,
        StorageReferenceRemovalSchema.Added,
        LegacyArchiveSchema.Migration,
        LegacyReturnSchema.Migration,
        LayoutJobSchema.Migration,
        StorageReferenceRemovalSchema.Migration,
        ProductIntakeSchema.Migration,
        ExtractionSchema.Migration,
        MistakeAnalysisSchema.Migration,
        ConversationMistakeSchema.Migration,
        RetiredSourceSchema.Migration,
        ExtractionCorrectionsSchema.Migration,
        WorksheetAnalysisSchema.Migration,
        ExtractionDeletionSchema.Migration,
        ImageVariantSchema.Migration,
        UnifiedMistakeSchema.Migration,
        ExtractionCallerRecoverySchema.Migration,
        UnifiedSourceContractionSchema.Migration,
        IdleAnalysisRemovalSchema.Migration,
        RetiredIntakeTablesSchema.Migration,
        PracticeRemovalSchema.Migration,
        ReleaseQuestionBinding.MigrationId,
        ConversationRemovalSchema.Migration,
        ManagedLegacyImageSchema.Migration,
        SeparateCatalogQuestionId.MigrationId,
        FinalRemovalReceipt.MigrationId,
        ArchiveReviewedExtractions.MigrationId,
        WorksheetArchive.MigrationId,
        OptionalExamDetails.MigrationId,
        ImageLayoutMigration.MigrationId,
        FlatExamImages.MigrationId,
        ExamMistakes.MigrationId,
        StudentWorksheets.MigrationId,
        ArchivePageUses.MigrationId,
        ExamAnnotations.MigrationId,
        ExamSectionScores.MigrationId,
        ExamReports.MigrationId,
        ExamPublications.MigrationId,
        ImageReconciliation.MigrationId,
        ExamOperations.MigrationId,
        ExamExports.MigrationId,
        PaperRecordRevisions.MigrationId,
        MaterialAnnotations.MigrationId,
        ReviewQueue.MigrationId,
        ReviewSignals.MigrationId,
        MaterialOnlySignals.MigrationId,
        MaterialOrigins.MigrationId,
        DirectMistakes.MigrationId,
        ImageIdentity.MigrationId,
        ImageOrientation.MigrationId,
        ArchiveReadiness.MigrationId,
        MistakeAnalysisFields.MigrationId,
        ExamUploadTime.MigrationId,
    ];

    private static int TargetVersion => MigrationChain.Length;

    private static readonly HashSet<string> ExpectedTables = Set("""
        mistake_item
        mistake_practice
        process_log
        reanalyze_job
        __EFMigrationsHistory
        """);

    private static readonly HashSet<string> ExpectedColumns = Set("""
        mistake_item|id|uuid|N
        mistake_item|student_id|character varying(36)|N
        mistake_item|subject|integer|N
        mistake_item|grade|integer|N
        mistake_item|source_upload_id|character varying(64)|N
        mistake_item|source_regions|jsonb|N
        mistake_item|review_status|integer|N
        mistake_item|reviewer_id|character varying(36)|Y
        mistake_item|reviewed_at|timestamp with time zone|Y
        mistake_item|root_cause|text|Y
        mistake_item|question_id|character varying(36)|Y
        mistake_item|created_at|timestamp with time zone|N
        mistake_item|updated_at|timestamp with time zone|Y
        mistake_practice|id|uuid|N
        mistake_practice|mistake_item_id|uuid|N
        mistake_practice|student_id|character varying(36)|N
        mistake_practice|practice_date|timestamp with time zone|N
        mistake_practice|image_paths|jsonb|N
        mistake_practice|student_answer|text|Y
        mistake_practice|is_correct|boolean|N
        mistake_practice|comments|text|Y
        process_log|id|uuid|N
        process_log|mistake_item_id|uuid|N
        process_log|student_id|character varying(36)|Y
        process_log|action|integer|N
        process_log|details|text|Y
        process_log|created_at|timestamp with time zone|N
        reanalyze_job|id|uuid|N
        reanalyze_job|item_id|uuid|N
        reanalyze_job|reviewer_id|character varying(36)|N
        reanalyze_job|student_id|character varying(36)|N
        reanalyze_job|teacher_description|text|Y
        reanalyze_job|previous_root_cause|text|Y
        reanalyze_job|status|integer|N
        reanalyze_job|error_message|text|Y
        reanalyze_job|new_root_cause|text|Y
        reanalyze_job|created_at|timestamp with time zone|N
        reanalyze_job|started_at|timestamp with time zone|Y
        reanalyze_job|completed_at|timestamp with time zone|Y
        reanalyze_job|vl_duration_ms|bigint|Y
        reanalyze_job|owner_id|uuid|Y
        reanalyze_job|lease_until|timestamp with time zone|Y
        reanalyze_job|fencing_version|bigint|N
        reanalyze_job|attempt|integer|N
        reanalyze_job|execution_root_cause|text|Y
        reanalyze_job|execution_input_digest|character varying(64)|Y
        __EFMigrationsHistory|MigrationId|character varying(150)|N
        __EFMigrationsHistory|ProductVersion|character varying(32)|N
        """);

    private static readonly HashSet<string> ExpectedIndexes = Set("""
        PK_mistake_item|mistake_item|id|U
        IX_mistake_item_created_at|mistake_item|created_at|N
        IX_mistake_item_review_status|mistake_item|review_status|N
        IX_mistake_item_source_upload_id|mistake_item|source_upload_id|N
        IX_mistake_item_student_id|mistake_item|student_id|N
        IX_mistake_item_student_id_subject_grade_review_status|mistake_item|student_id,subject,grade,review_status|N
        PK_mistake_practice|mistake_practice|id|U
        IX_mistake_practice_mistake_item_id|mistake_practice|mistake_item_id|N
        IX_mistake_practice_practice_date|mistake_practice|practice_date|N
        IX_mistake_practice_student_id|mistake_practice|student_id|N
        PK_process_log|process_log|id|U
        IX_process_log_created_at|process_log|created_at|N
        IX_process_log_mistake_item_id_created_at|process_log|mistake_item_id,created_at|N
        IX_process_log_student_id|process_log|student_id|N
        PK_reanalyze_job|reanalyze_job|id|U
        IX_reanalyze_job_Status_CreatedAt|reanalyze_job|status,created_at|N
        IX_reanalyze_job_ReviewerId_Status|reanalyze_job|reviewer_id,status|N
        IX_reanalyze_job_CompletedAt|reanalyze_job|completed_at|N
        PK___EFMigrationsHistory|__EFMigrationsHistory|MigrationId|U
        """);

    private static readonly HashSet<string> ExpectedConstraints = Set("""
        PK_mistake_item|p|id|-|-|-|V
        PK_mistake_practice|p|id|-|-|-|V
        FK_mistake_practice_mistake_item_mistake_item_id|f|mistake_item_id|mistake_item|id|c|V
        PK_process_log|p|id|-|-|-|V
        FK_process_log_mistake_item_mistake_item_id|f|mistake_item_id|mistake_item|id|c|V
        PK_reanalyze_job|p|id|-|-|-|V
        PK___EFMigrationsHistory|p|MigrationId|-|-|-|V
        """);

    /// <summary>
    /// Normal startup entry: upgrades an empty or known database to the target schema, or verifies an
    /// existing target without writing.
    /// </summary>
    public static async Task InitializeAsync(MistakeDbContext context, ILoggerFactory loggerFactory,
        CancellationToken cancellationToken = default)
    {
        var logger = loggerFactory.CreateLogger("DatabaseInitializer");
        var result = await UpgradeToTargetAsync(context, null, cancellationToken).ConfigureAwait(false);
        await ArchivePageBackfill.RunAsync(context, logger, cancellationToken).ConfigureAwait(false);
        if (result.ArchivedRows > 0 || result.ResetImagePaths > 0)
            logger.LogWarning(
                "Mistake legacy schema converged: {ArchivedRows} removed or rewritten rows/values archived in legacy_archive; {ResetImagePaths} invalid mistake_practice.image_paths values reset to []",
                result.ArchivedRows, result.ResetImagePaths);
        if (result.Upgraded)
            logger.LogInformation(
                "Mistake database schema verified at target version {TargetVersion} after automatic upgrade from version {FromVersion}; steps: {Steps}",
                result.ToVersion, result.FromVersion, string.Join(", ", result.Steps));
        else
            logger.LogInformation("Mistake database schema verified at target version {TargetVersion}; no upgrade needed",
                result.ToVersion);
    }

    /// <summary>
    /// Upgrades an empty, known or legacy auto-maintained database to the target schema in one transaction under the
    /// shared advisory lock. A target database is left unchanged. Legacy structures are first converged to a known
    /// shape, with every removed or rewritten value archived in <c>legacy_archive</c>. Unsupported structures are
    /// rejected; a failed upgrade rolls back as a whole. Commands inside the upgrade are not bound by the connection's
    /// command timeout and stop only on cancellation or failure.
    /// </summary>
    /// <param name="expectedDatabase">When not null, the connected database name must match exactly.</param>
    public static async Task<DatabaseUpgradeResult> UpgradeToTargetAsync(MistakeDbContext context,
        string? expectedDatabase = null, CancellationToken cancellationToken = default)
    {
        if (expectedDatabase is not null &&
            !string.Equals(expectedDatabase, context.Database.GetDbConnection().Database, StringComparison.Ordinal))
            throw new InvalidOperationException(
                "Mistake database upgrade refused: --database does not match the connected database. Database unchanged.");

        var commandTimeout = context.Database.GetCommandTimeout();
        context.Database.SetCommandTimeout(0);
        try
        {
            return await UpgradeInTransactionAsync(context, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            context.Database.SetCommandTimeout(commandTimeout);
        }
    }

    private static async Task<DatabaseUpgradeResult> UpgradeInTransactionAsync(MistakeDbContext context,
        CancellationToken cancellationToken)
    {
        await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken)
            .ConfigureAwait(false);
        // Instances starting together serialize here; a waiter reclassifies after the winner commits.
        await context.Database.ExecuteSqlRawAsync($"SELECT pg_advisory_xact_lock({UpgradeLockKey})", cancellationToken)
            .ConfigureAwait(false);
        var connection = context.Database.GetDbConnection();
        var stage = new LegacyArchiveStage(connection);
        List<string> steps;
        try
        {
            steps = await LegacySchemaNormalizer.NormalizeAsync(connection, stage, [Initial, ProcessLog, Reanalyze], Initial,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            throw new InvalidOperationException(
                $"Mistake legacy schema convergence failed before commit ({Reason(error)}); the transaction rolls back and the database stays unchanged.");
        }
        var before = await ClassifyAsync(connection, cancellationToken).ConfigureAwait(false);
        if (before.Kind == SchemaKind.Invalid)
            throw new InvalidOperationException(steps.Count == 0 ? before.Diagnostic :
                $"{before.Diagnostic} Legacy convergence was rolled back.");
        if (before.Target && steps.Count == 0)
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return new DatabaseUpgradeResult(before.Version, before.Version, []);
        }

        var resetPaths = 0;
        long archived;
        try
        {
            resetPaths = await LegacySchemaNormalizer.ResetInvalidTextPathsAsync(connection, stage, cancellationToken)
                .ConfigureAwait(false);
            if (resetPaths > 0)
                steps.Add($"archive and reset {resetPaths} invalid mistake_practice.image_paths values");
            if (before.Kind == SchemaKind.Empty)
            {
                // Npgsql 10 probes a missing history table by querying it. Create
                // the canonical table inside our transaction first so that probe
                // cannot abort the transaction; rollback still covers all DDL.
                await context.Database.ExecuteSqlRawAsync(
                    context.GetService<IHistoryRepository>().GetCreateIfNotExistsScript(), cancellationToken)
                    .ConfigureAwait(false);
                await context.Database.MigrateAsync(cancellationToken).ConfigureAwait(false);
                steps.Add("apply all migrations");
            }
            else
            {
                if (before.Kind is SchemaKind.MisstampedTextPaths or SchemaKind.MisstampedLowercaseIndex)
                {
                    if (before.Kind == SchemaKind.MisstampedLowercaseIndex)
                    {
                        await context.Database.ExecuteSqlRawAsync(
                            "ALTER INDEX public.ix_process_log_student_id RENAME TO \"IX_process_log_student_id\"",
                            cancellationToken).ConfigureAwait(false);
                        steps.Add("rename ix_process_log_student_id");
                    }
                    // Keep the source rows stable while checking their semantics and changing the column type.
                    await context.Database.ExecuteSqlRawAsync(
                        "LOCK TABLE public.mistake_practice IN ACCESS EXCLUSIVE MODE", cancellationToken).ConfigureAwait(false);
                    var paths = await ReadPathsAsync(connection, cancellationToken).ConfigureAwait(false);
                    await context.Database.ExecuteSqlRawAsync(
                        "ALTER TABLE public.mistake_practice ALTER COLUMN image_paths TYPE jsonb USING image_paths::jsonb",
                        cancellationToken).ConfigureAwait(false);
                    var convertedPaths = await ReadPathsAsync(connection, cancellationToken).ConfigureAwait(false);
                    if (!SamePaths(paths, convertedPaths))
                        throw new UpgradeStepException("Mistake practice paths changed during conversion.");
                    steps.Add("convert mistake_practice.image_paths to jsonb");
                    await InsertRootCauseHistoryAsync(context, cancellationToken).ConfigureAwait(false);
                    steps.Add($"record {RootCause}");
                }
                else if (before.Kind == SchemaKind.LegacyRuntime)
                {
                    // The column was already renamed by an older runtime. Only the verified history row is missing.
                    await InsertRootCauseHistoryAsync(context, cancellationToken).ConfigureAwait(false);
                    steps.Add($"record {RootCause}");
                }
                else if (before.Version < 4)
                {
                    await context.GetService<IMigrator>().MigrateAsync(RootCause, cancellationToken).ConfigureAwait(false);
                    steps.Add($"migrate to {RootCause}");
                }

                await context.GetService<IMigrator>().MigrateAsync(MigrationChain[^1], cancellationToken)
                    .ConfigureAwait(false);
                steps.Add($"migrate to {MigrationChain[^1]}");
            }

            archived = await stage.FlushAsync(cancellationToken).ConfigureAwait(false);
            if (archived > 0)
                steps.Add($"archive {archived} legacy rows/values in legacy_archive");
            var after = await ClassifyAsync(connection, cancellationToken).ConfigureAwait(false);
            if (after.Kind != SchemaKind.Ready || !after.Target)
                throw new UpgradeStepException($"Mistake upgrade verification failed: {after.Diagnostic}");
            steps.Add("verify target schema");
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            throw new InvalidOperationException(
                $"Mistake database upgrade from version {before.Version} failed before commit ({Reason(error)}); the transaction rolls back and the database stays unchanged.");
        }
        // A connection failure during COMMIT has an unknown outcome. The next start reclassifies the database.
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new DatabaseUpgradeResult(before.Version, TargetVersion, steps)
        {
            ArchivedRows = archived,
            ResetImagePaths = resetPaths,
        };
    }

    // Provider messages can quote row values, so only our own diagnostics and the SQLSTATE are surfaced.
    // A migration's own guard (RAISE with a bare identifier such as unified_mistake_contraction_mismatch) names its
    // reason; any other database message may carry data and is reduced to its SQLSTATE.
    private static string Reason(Exception error) =>
        error is UpgradeStepException ? error.Message :
        error is Npgsql.PostgresException { SqlState: "P0001" } raised && GuardReason().IsMatch(raised.MessageText)
            ? $"SQLSTATE P0001 {raised.MessageText}" :
        error is DbException { SqlState: not null } dbError ? $"SQLSTATE {dbError.SqlState}" : error.GetType().Name;

    [System.Text.RegularExpressions.GeneratedRegex("^[a-z][a-z_]{0,62}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex GuardReason();

    private static Task<int> InsertRootCauseHistoryAsync(MistakeDbContext context, CancellationToken cancellationToken) =>
        context.Database.ExecuteSqlRawAsync(
            $"INSERT INTO public.\"__EFMigrationsHistory\" (\"MigrationId\",\"ProductVersion\") VALUES ('{RootCause}','8.0.11')",
            cancellationToken);

    private static async Task<Dictionary<Guid, string[]>> ReadPathsAsync(DbConnection connection,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, image_paths::text FROM public.mistake_practice ORDER BY id";
        command.CommandTimeout = 0;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var paths = new Dictionary<Guid, string[]>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            string[] values;
            try
            {
                using var document = JsonDocument.Parse(reader.GetString(1));
                if (document.RootElement.ValueKind != JsonValueKind.Array ||
                    document.RootElement.EnumerateArray().Any(value => value.ValueKind != JsonValueKind.String))
                    throw new UpgradeStepException("Mistake practice paths must be JSON arrays of strings.");
                values = document.RootElement.EnumerateArray().Select(value => value.GetString()!).ToArray();
            }
            catch (JsonException)
            {
                throw new UpgradeStepException("Mistake practice paths must be JSON arrays of strings.");
            }
            paths.Add(reader.GetGuid(0), values);
        }
        return paths;
    }

    private static bool SamePaths(Dictionary<Guid, string[]> before, Dictionary<Guid, string[]> after) =>
        before.Count == after.Count && before.All(row =>
            after.TryGetValue(row.Key, out var values) && row.Value.SequenceEqual(values, StringComparer.Ordinal));

    private static async Task<SchemaState> ClassifyAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        var relations = await ReadSetAsync(connection, """
            SELECT relname FROM pg_class WHERE relnamespace = 'public'::regnamespace
            AND relkind IN ('r','p','v','m','f','S') ORDER BY relname
            """, cancellationToken).ConfigureAwait(false);
        var routines = await ReadSetAsync(connection,
            "SELECT proname FROM pg_proc WHERE pronamespace='public'::regnamespace ORDER BY proname",
            cancellationToken).ConfigureAwait(false);

        if (relations.Count == 0)
            return new SchemaState(SchemaKind.Empty, false, 0, "Mistake database is empty.");
        if (relations.Contains("mistake"))
            return Invalid("legacy relation public.mistake exists.");
        if (!relations.Contains("__EFMigrationsHistory"))
            return Invalid("missing relation __EFMigrationsHistory.");
        var history = await ReadSetAsync(connection,
            // EF 10 stamps newly applied migrations with its own version. Compare
            // that supported stamp with the legacy chain without rewriting rows.
            """
            SELECT "MigrationId" || '|' || CASE "ProductVersion"
                WHEN '10.0.13' THEN '8.0.11' ELSE "ProductVersion" END
            FROM public."__EFMigrationsHistory" ORDER BY "MigrationId"
            """,
            cancellationToken).ConfigureAwait(false);
        var version = history.Count;
        if (version == 0 || version > TargetVersion ||
            !MigrationChain.Take(version).All(id => history.Contains($"{id}|8.0.11")))
            return Invalid("migration history does not match a supported exact version chain.");
        // Name the leftover directly instead of reporting it as a routine or relation mismatch.
        if (version >= 10 && !StorageReferenceRemovalSchema.Present(version) &&
            (relations.Contains(RetiredStorageReferenceSchema.Table) || routines.Contains("guard_storage_reference_snapshot")))
            return Invalid("retired relation storage_reference_snapshot or function guard_storage_reference_snapshot still exists after its drop migration.");

        var schema = new SchemaVersion(version);
        if (version >= 6)
        {
            var diagnostic = await SourceIntakeCatalog.VerifyRoutinesAsync(connection, schema, cancellationToken);
            if (diagnostic != null) return Invalid(diagnostic);
        }
        else if (routines.Count > 0) return Invalid($"unexpected public routine {routines.Order(StringComparer.Ordinal).First()}.");
        var expectedTables = new HashSet<string>(ExpectedTables, StringComparer.Ordinal);
        if (!RetiredIntakeTablesSchema.ReanalyzePresent(version)) expectedTables.Remove("reanalyze_job");
        if (schema.ManagedIntake) expectedTables.UnionWith(SourceIntakeCatalog.Tables);
        if (schema.Targets) expectedTables.UnionWith(SourceTargetCatalog.Tables);
        if (schema.Returns) expectedTables.UnionWith(SourceReturnCatalog.Tables);
        if (schema.Handoffs) expectedTables.UnionWith(SourceHandoffCatalog.Tables);
        if (schema.StorageReferences) expectedTables.Add(RetiredStorageReferenceSchema.Table);
        if (schema.Archive) expectedTables.UnionWith(LegacyArchiveSchema.Relations);
        if (schema.LegacyReturns) expectedTables.UnionWith(LegacyReturnCatalog.Tables);
        if (schema.LayoutJobs) expectedTables.UnionWith(LayoutJobCatalog.Tables);
        if (RetiredIntakeTablesSchema.IntakePresent(version)) expectedTables.Add("product_intake_request");
        if (schema.Extractions) expectedTables.UnionWith(ExtractionSchema.Tables);
        if (MistakeAnalysisSchema.Present(version)) expectedTables.Add("mistake_analysis");
        if (ConversationRemovalSchema.Present(version)) expectedTables.UnionWith(ConversationMistakeSchema.Tables);
        if (schema.Corrections) expectedTables.UnionWith(ExtractionCorrectionsSchema.Tables);
        if (schema.Deletion) expectedTables.Add("extraction_deletion");
        if (version >= 57)
        {
            expectedTables.UnionWith(["image", "image_file"]);
            expectedTables.UnionWith(ImageReferences.Documents.Keys.Select(t => t + "_images"));
        }
        if (version >= 38) expectedTables.Add("image_location");
        if (version >= 43) expectedTables.Add("student_exam_annotation");
        if (version >= 45) expectedTables.UnionWith(["exam_report", "exam_report_revision"]);
        if (version >= 47) expectedTables.Add("image_reconciliation");
        if (version >= 49) expectedTables.Add("exam_export");
        if (version >= 50) expectedTables.Add("paper_record_revision");
        if (version >= 52) expectedTables.UnionWith(["data_feedback", "review_task"]);
        if (version >= 51) expectedTables.Add("student_material_annotation");
        if (version >= 48) expectedTables.UnionWith(["exam_operation", "exam_operation_part"]);
        if (version >= 46) expectedTables.Add("exam_publication");
        if (version >= 42) expectedTables.UnionWith(["archive_page_use", "archive_page_cursor"]);
        if (version >= 41) expectedTables.Add("student_worksheet");
        if (version >= 36) expectedTables.UnionWith(["worksheet_page", "student_exam"]);
        if (version >= 23) expectedTables.UnionWith(ImageVariantSchema.Tables);
        if (version >= 32) expectedTables.Add("managed_legacy_image");
        if (schema.RetiredPractice) expectedTables.Remove("mistake_practice");
        var mismatch = Compare("relation", expectedTables, relations);
        if (mismatch is not null) return Invalid(mismatch);

        var columns = await ReadSetAsync(connection, """
            SELECT c.relname || '|' || a.attname || '|' || format_type(a.atttypid,a.atttypmod) || '|' ||
                   CASE WHEN a.attnotnull THEN 'N' ELSE 'Y' END
            FROM pg_attribute a JOIN pg_class c ON c.oid=a.attrelid
            WHERE c.relnamespace='public'::regnamespace AND c.relkind='r'
              AND a.attnum>0 AND NOT a.attisdropped ORDER BY c.relname,a.attnum
            """, cancellationToken).ConfigureAwait(false);
        var expectedColumns = new HashSet<string>(ExpectedColumns, StringComparer.Ordinal);
        if (schema.RetiredPractice) expectedColumns.RemoveWhere(column => column.StartsWith("mistake_practice|", StringComparison.Ordinal));
        if (schema.ManagedIntake) expectedColumns.UnionWith(SourceIntakeCatalog.Columns);
        if (schema.Targets) expectedColumns.UnionWith(SourceTargetCatalog.Columns);
        if (schema.Returns) expectedColumns.UnionWith(SourceReturnCatalog.Columns);
        if (schema.Handoffs) expectedColumns.UnionWith(SourceHandoffCatalog.Columns);
        if (schema.StorageReferences) expectedColumns.UnionWith(RetiredStorageReferenceSchema.Columns);
        if (schema.Archive) expectedColumns.UnionWith(LegacyArchiveSchema.Columns);
        if (schema.LegacyReturns) expectedColumns.UnionWith(LegacyReturnCatalog.Columns);
        if (schema.LayoutJobs) expectedColumns.UnionWith(LayoutJobCatalog.Columns);
        if (RetiredIntakeTablesSchema.IntakePresent(version)) expectedColumns.UnionWith(ProductIntakeSchema.Columns);
        if (schema.Extractions) expectedColumns.UnionWith(ExtractionSchema.Columns);
        if (MistakeAnalysisSchema.Present(version)) expectedColumns.UnionWith(MistakeAnalysisSchema.Columns);
        if (ConversationRemovalSchema.Present(version)) expectedColumns.UnionWith(ConversationMistakeSchema.Columns);
        if (schema.Corrections) expectedColumns.UnionWith(ExtractionCorrectionsSchema.Columns);
        if (version >= 21) expectedColumns.Add(WorksheetAnalysisSchema.Column);
        if (schema.Deletion)
        {
            expectedColumns.Remove("extraction_job|grade|integer|N");
            expectedColumns.UnionWith(ExtractionDeletionSchema.Columns);
        }
        if (version >= 35) expectedColumns.UnionWith(["extraction_job|archived_at|timestamp with time zone|Y",
            "extraction_job|archive_request_key|uuid|Y", "extraction_revision|withdrawal_json|jsonb|Y"]);
        if (version >= 34) expectedColumns.Add("extraction_deletion|final_removal|jsonb|Y");
        if (version >= 45) expectedColumns.UnionWith(ExamReports.Columns);
        if (version >= 47) expectedColumns.UnionWith(ImageReconciliation.Columns);
        if (version >= 49) expectedColumns.UnionWith(ExamExports.Columns);
        if (version >= 50) expectedColumns.UnionWith(PaperRecordRevisions.Columns);
        if (version >= 52) expectedColumns.UnionWith(ReviewQueueSchema.Columns);
        if (version >= 55) expectedColumns.UnionWith([
            "mistake_item|material_kind|text|Y", "mistake_item|material_id|uuid|Y", "mistake_item|material_question_id|uuid|Y"]);
        if (version >= 56)
        {
            expectedColumns.ExceptWith(["mistake_item|review_status|integer|N",
                "mistake_item|reviewer_id|character varying(36)|Y", "mistake_item|reviewed_at|timestamp with time zone|Y"]);
            expectedColumns.Add("mistake_item|withdrawn_at|timestamp with time zone|Y");
        }
        if (version >= 51) expectedColumns.UnionWith(MaterialAnnotations.Columns);
        if (version >= 48) expectedColumns.UnionWith(ExamOperations.Columns);
        if (version >= 46) expectedColumns.UnionWith(ExamPublications.Columns);
        if (version >= 44) expectedColumns.UnionWith([
            "student_exam|score_a|numeric|Y", "student_exam|max_score_a|numeric|Y",
            "student_exam|score_b|numeric|Y", "student_exam|max_score_b|numeric|Y", "student_exam|score_token|uuid|N"]);
        if (version >= 43) expectedColumns.UnionWith([
            "student_exam_annotation|student_id|text|N", "student_exam_annotation|exam_id|uuid|N",
            "student_exam_annotation|position|integer|N", "student_exam_annotation|page_id|uuid|N",
            "student_exam_annotation|document_json|jsonb|N", "student_exam_annotation|edit_token|uuid|N",
            "student_exam_annotation|updated_by|uuid|N", "student_exam_annotation|updated_at|timestamp with time zone|N"]);
        if (version >= 42) expectedColumns.UnionWith([
            "archive_page_use|student_id|text|N", "archive_page_use|page_id|uuid|N", "archive_page_use|scope|text|N",
            "archive_page_use|archive_id|uuid|N", "archive_page_use|position|smallint|N",
            "archive_page_cursor|kind|text|N", "archive_page_cursor|student_id|text|N",
            "archive_page_cursor|caller|text|N", "archive_page_cursor|id|uuid|N"]);
        if (version >= 41) expectedColumns.UnionWith([
            "student_worksheet|student_id|text|N", "student_worksheet|caller|text|N", "student_worksheet|id|uuid|N",
            "student_worksheet|pages|uuid[]|N", "student_worksheet|admission_hash|text|N",
            "student_worksheet|created_at|timestamp with time zone|N", "student_worksheet|analysis_job|uuid|Y",
            "student_worksheet|result_total|integer|Y", "student_worksheet|result_incorrect|integer|Y",
            "student_worksheet|result_uncertain|integer|Y"]);
        if (version >= 40) expectedColumns.UnionWith(["mistake_item|source_exam_id|uuid|Y", "extraction_deletion|status_before_deletion|text|Y"]);
        if (version >= 58) expectedColumns.UnionWith(ImageOrientation.Columns);
        if (version >= 59) expectedColumns.UnionWith(["worksheet_page|pending_image|uuid|Y", "worksheet_page|upload_digest|text|Y",
            "student_exam|review_pending|timestamp with time zone|Y", "student_worksheet|review_pending|timestamp with time zone|Y"]);
        if (version >= 60) expectedColumns.UnionWith(MistakeAnalysisFields.Columns);
        if (version >= 61) expectedColumns.UnionWith(ExamUploadTime.Columns);
        if (version >= 57) expectedColumns.UnionWith(ImageIdentity.Columns);
        if (version >= 38) expectedColumns.UnionWith(ImageLayoutMigration.Columns);
        if (version >= 36) expectedColumns.UnionWith(WorksheetArchive.Columns);
        if (version >= 37)
        {
            foreach (var column in new[] { "student_exam|title|text", "student_exam|subject|integer", "student_exam|exam_date|date" })
            {
                expectedColumns.Remove(column + "|N");
                expectedColumns.Add(column + "|Y");
            }
        }
        if (version >= 23) expectedColumns.UnionWith(ImageVariantSchema.Columns);
        if (version >= 32) expectedColumns.UnionWith(["managed_legacy_image|path|text|N", "managed_legacy_image|store|text|N",
            "managed_legacy_image|sha256|text|N", "managed_legacy_image|media_type|text|N", "managed_legacy_image|item_count|integer|N",
            "managed_legacy_image|original|bytea|Y", "managed_legacy_image|next_attempt|timestamp with time zone|Y"]);
        if (version >= 24) expectedColumns.UnionWith(UnifiedMistakeSchema.Columns);
        if (version >= 26) expectedColumns.ExceptWith(UnifiedSourceContractionSchema.DroppedColumns);
        if (!RetiredIntakeTablesSchema.ReanalyzePresent(version))
            expectedColumns.RemoveWhere(column => column.StartsWith("reanalyze_job|", StringComparison.Ordinal));
        else if (version < 5)
            expectedColumns.RemoveWhere(column => column.StartsWith("reanalyze_job|owner_id|", StringComparison.Ordinal)
                || column.StartsWith("reanalyze_job|lease_until|", StringComparison.Ordinal)
                || column.StartsWith("reanalyze_job|fencing_version|", StringComparison.Ordinal)
                || column.StartsWith("reanalyze_job|attempt|", StringComparison.Ordinal)
                || column.StartsWith("reanalyze_job|execution_root_cause|", StringComparison.Ordinal)
                || column.StartsWith("reanalyze_job|execution_input_digest|", StringComparison.Ordinal));
        if (version < 2)
        {
            expectedColumns.Remove("process_log|student_id|character varying(36)|Y");
            expectedColumns.Remove("mistake_practice|image_paths|jsonb|N");
            expectedColumns.Add("mistake_practice|image_paths|text|N");
        }
        if (version < 4)
        {
            expectedColumns.Remove("mistake_item|root_cause|text|Y");
            expectedColumns.Add("mistake_item|review_comment|text|Y");
        }
        var legacyColumns = new HashSet<string>(expectedColumns, StringComparer.Ordinal);
        legacyColumns.Remove("mistake_item|review_comment|text|Y");
        legacyColumns.Add("mistake_item|root_cause|text|Y");
        var misstampedColumns = new HashSet<string>(legacyColumns, StringComparer.Ordinal);
        misstampedColumns.Remove("mistake_practice|image_paths|jsonb|N");
        misstampedColumns.Add("mistake_practice|image_paths|text|N");
        // The variant is chosen by its distinguishing columns, so a deviation is reported against that variant.
        var rootCauseVariant = version == 3 && columns.Contains("mistake_item|root_cause|text|Y");
        var misstampedTextPaths = rootCauseVariant && columns.Contains("mistake_practice|image_paths|text|N");
        var legacyRuntime = rootCauseVariant && !misstampedTextPaths;
        mismatch = Compare("column/type/nullability",
            misstampedTextPaths ? misstampedColumns : legacyRuntime ? legacyColumns : expectedColumns, columns);
        if (mismatch is not null) return Invalid(mismatch);

        var defaults = await ReadSetAsync(connection, """
            SELECT c.relname || '|' || a.attname || '|' || pg_get_expr(d.adbin,d.adrelid)
            FROM pg_attrdef d JOIN pg_attribute a ON a.attrelid=d.adrelid AND a.attnum=d.adnum
                JOIN pg_class c ON c.oid=d.adrelid
            WHERE c.relnamespace='public'::regnamespace ORDER BY c.relname,a.attname
            """, cancellationToken).ConfigureAwait(false);
        var expectedDefaults = !RetiredIntakeTablesSchema.ReanalyzePresent(version) ? Set("") : version >= 5
            ? Set("reanalyze_job|status|1\nreanalyze_job|attempt|0\nreanalyze_job|fencing_version|0")
            : Set("reanalyze_job|status|1");
        if (schema.Extractions) expectedDefaults.UnionWith(ExtractionSchema.Defaults);
        if (ConversationRemovalSchema.Present(version)) expectedDefaults.Add("mistake_item|conversation_active|false");
        if (version >= 44) expectedDefaults.Add("student_exam|score_token|gen_random_uuid()");
        if (version >= 61) expectedDefaults.Add("student_exam|created_at|clock_timestamp()");
        if (version >= 58) expectedDefaults.Add("image|retry_count|0");
        if (version >= 57) expectedDefaults.UnionWith(["image_file|variant|'full'::text", "image|revision|1"]);
        mismatch = Compare("column default", expectedDefaults, defaults);
        if (mismatch is not null) return Invalid(mismatch);

        var triggers = await ReadSetAsync(connection, """
            SELECT t.tgname FROM pg_trigger t JOIN pg_class c ON c.oid=t.tgrelid
            WHERE c.relnamespace='public'::regnamespace AND NOT t.tgisinternal ORDER BY t.tgname
            """, cancellationToken).ConfigureAwait(false);
        if (version >= 6)
        {
            var diagnostic = await SourceIntakeCatalog.VerifyTriggersAsync(connection, schema, cancellationToken);
            if (diagnostic != null) return Invalid(diagnostic);
        }
        else if (triggers.Count > 0) return Invalid($"unexpected trigger {triggers.Order(StringComparer.Ordinal).First()}.");

        var indexes = await ReadSetAsync(connection, """
            SELECT idx.relname || '|' || tbl.relname || '|' ||
                   CASE WHEN i.indisvalid AND i.indisready AND i.indnatts=i.indnkeyatts AND idx.relam=(SELECT oid FROM pg_am WHERE amname='btree') AND i.indpred IS NULL AND i.indexprs IS NULL THEN
                       array_to_string(ARRAY(SELECT replace(pg_get_indexdef(i.indexrelid,n,true), '"', '')
                           FROM generate_series(1,i.indnkeyatts) n), ',') ELSE '#invalid' END || '|' ||
                   CASE WHEN i.indisunique THEN 'U' ELSE 'N' END
            FROM pg_index i JOIN pg_class idx ON idx.oid=i.indexrelid
                JOIN pg_class tbl ON tbl.oid=i.indrelid
            WHERE tbl.relnamespace='public'::regnamespace ORDER BY idx.relname
            """, cancellationToken).ConfigureAwait(false);
        var expectedIndexes = new HashSet<string>(ExpectedIndexes, StringComparer.Ordinal);
        if (schema.RetiredPractice) expectedIndexes.RemoveWhere(index => index.Contains("|mistake_practice|", StringComparison.Ordinal));
        if (schema.ManagedIntake) expectedIndexes.UnionWith(SourceIntakeCatalog.Indexes);
        if (schema.Targets) expectedIndexes.UnionWith(SourceTargetCatalog.Indexes);
        if (schema.Returns) expectedIndexes.UnionWith(SourceReturnCatalog.Indexes);
        if (schema.Handoffs) expectedIndexes.UnionWith(SourceHandoffCatalog.Indexes);
        if (schema.StorageReferences) expectedIndexes.UnionWith(RetiredStorageReferenceSchema.Indexes);
        if (schema.Archive) expectedIndexes.UnionWith(LegacyArchiveSchema.Indexes);
        if (schema.LegacyReturns) expectedIndexes.UnionWith(LegacyReturnCatalog.Indexes);
        if (schema.LayoutJobs) expectedIndexes.UnionWith(LayoutJobCatalog.Indexes);
        if (RetiredIntakeTablesSchema.IntakePresent(version)) expectedIndexes.Add("PK_product_intake_request|product_intake_request|request_id|U");
        if (schema.Extractions) expectedIndexes.UnionWith(ExtractionSchema.Indexes);
        if (MistakeAnalysisSchema.Present(version)) expectedIndexes.Add("PK_mistake_analysis|mistake_analysis|mistake_item_id|U");
        if (ConversationRemovalSchema.Present(version)) expectedIndexes.UnionWith(ConversationMistakeSchema.Indexes);
        if (schema.Corrections) expectedIndexes.UnionWith(ExtractionCorrectionsSchema.Indexes);
        if (schema.Deletion) expectedIndexes.UnionWith(ExtractionDeletionSchema.Indexes);
        if (version >= 45) expectedIndexes.UnionWith(ExamReports.Indexes);
        if (version >= 47) expectedIndexes.Add("image_reconciliation_pkey|image_reconciliation|id|U");
        if (version >= 49) expectedIndexes.UnionWith([
            "exam_export_pkey|exam_export|id|U",
            "exam_export_request_idx|exam_export|owner_key,request_key|U",
            "exam_export_exam_idx|exam_export|student_id,exam_id|N",
            "exam_export_expiry_idx|exam_export|expires_at|N"]);
        if (version >= 50) expectedIndexes.UnionWith(PaperRecordRevisions.Indexes);
        if (version >= 52) expectedIndexes.UnionWith(ReviewQueueSchema.Indexes);
        if (version >= 56)
        {
            expectedIndexes.Remove("IX_mistake_item_review_status|mistake_item|review_status|N");
            expectedIndexes.Remove("IX_mistake_item_student_id_subject_grade_review_status|mistake_item|student_id,subject,grade,review_status|N");
            expectedIndexes.Add("IX_mistake_item_student_id_subject_grade|mistake_item|student_id,subject,grade|N");
        }
        if (version >= 55) expectedIndexes.Add("mistake_material_idx|mistake_item|student_id,material_kind,material_id,material_question_id,source_caller|U");
        if (version >= 51) expectedIndexes.UnionWith(MaterialAnnotations.Indexes);
        if (version >= 48) expectedIndexes.UnionWith([
            "exam_operation_pkey|exam_operation|caller,request_id|U",
            "exam_operation_expiry_idx|exam_operation|expires_at|N",
            "exam_operation_exam_idx|exam_operation|student_id,exam_id|N",
            "exam_operation_part_pkey|exam_operation_part|caller,request_id,part_no|U"]);
        if (version >= 46) expectedIndexes.UnionWith([
            "exam_publication_pkey|exam_publication|report_id,revision|U",
            "exam_publication_request_idx|exam_publication|report_id,request_key|U"]);
        if (version >= 43) expectedIndexes.Add("student_exam_annotation_pkey|student_exam_annotation|student_id,exam_id,position|U");
        if (version >= 42) expectedIndexes.UnionWith([
            "archive_page_use_pkey|archive_page_use|student_id,page_id,scope|U",
            "archive_page_cursor_pkey|archive_page_cursor|kind|U"]);
        if (version >= 41) expectedIndexes.UnionWith([
            "student_worksheet_pkey|student_worksheet|student_id,caller,id|U",
            "student_worksheet_date_idx|student_worksheet|student_id,caller,created_at,id|N",
            "student_worksheet_analysis_idx|student_worksheet|analysis_job|U"]);
        if (version >= 40) expectedIndexes.Add("mistake_item_source_exam_idx|mistake_item|student_id,source_exam_id|N");
        if (version >= 58) expectedIndexes.UnionWith(["image_orientation_due|image|orientation_status,next_retry_at|N","image_orientation_retired|image_file|retired_at|N"]);
        if (version >= 59) expectedIndexes.Add("worksheet_pending|worksheet_page|pending_image|N");
        if (version >= 61) expectedIndexes.UnionWith(ExamUploadTime.Indexes);
        if (version >= 57) expectedIndexes.UnionWith(ImageIdentity.Indexes);
        if (version >= 38) expectedIndexes.UnionWith(["image_location_pkey|image_location|handle|U", "image_location_due|image_location|next_attempt|N", "image_location_source|image_location|source|N", "image_location_target|image_location|target|N"]);
        if (version >= 36) expectedIndexes.UnionWith(["worksheet_page_pkey|worksheet_page|student_id,id|U", "student_exam_pkey|student_exam|student_id,id|U", "student_exam_date_idx|student_exam|student_id,exam_date,id|N"]);
        if (version >= 23) expectedIndexes.UnionWith(ImageVariantSchema.Indexes);
        if (version >= 32) expectedIndexes.UnionWith(["managed_legacy_image_pkey|managed_legacy_image|path|U", "ix_managed_legacy_image_due|managed_legacy_image|next_attempt|N"]);
        if (!RetiredIntakeTablesSchema.ReanalyzePresent(version))
            expectedIndexes.RemoveWhere(index => index.Contains("|reanalyze_job|", StringComparison.Ordinal));
        if (version < 2)
            expectedIndexes.Remove("IX_process_log_student_id|process_log|student_id|N");
        var lowercaseIndexes = new HashSet<string>(expectedIndexes, StringComparer.Ordinal);
        lowercaseIndexes.Remove("IX_process_log_student_id|process_log|student_id|N");
        lowercaseIndexes.Add("ix_process_log_student_id|process_log|student_id|N");
        var misstampedLowercaseIndex = misstampedTextPaths && indexes.Contains("ix_process_log_student_id|process_log|student_id|N");
        if (misstampedLowercaseIndex)
        {
            var definitions = await ReadSetAsync(connection,
                "SELECT pg_get_indexdef(to_regclass('public.ix_process_log_student_id'))",
                cancellationToken).ConfigureAwait(false);
            if (!definitions.SetEquals(Set(
                "CREATE INDEX ix_process_log_student_id ON public.process_log USING btree (student_id)")))
                return Invalid("unexpected definition for index ix_process_log_student_id.");
        }
        mismatch = Compare("index", misstampedLowercaseIndex ? lowercaseIndexes : expectedIndexes, indexes);
        if (mismatch is not null) return Invalid(mismatch);

        // PostgreSQL 18 also catalogs NOT NULL constraints; validated nullability is checked above via attnotnull.
        var constraints = await ReadSetAsync(connection, """
            SELECT c.conname || '|' || c.contype::text || '|' ||
                   array_to_string(ARRAY(SELECT a.attname FROM unnest(c.conkey) WITH ORDINALITY k(attnum,ord)
                       JOIN pg_attribute a ON a.attrelid=c.conrelid AND a.attnum=k.attnum ORDER BY k.ord), ',') || '|' ||
                   COALESCE(ref.relname,'-') || '|' ||
                   CASE WHEN c.contype='f' THEN array_to_string(ARRAY(SELECT a.attname
                       FROM unnest(c.confkey) WITH ORDINALITY k(attnum,ord)
                       JOIN pg_attribute a ON a.attrelid=c.confrelid AND a.attnum=k.attnum ORDER BY k.ord), ',') ELSE '-' END || '|' ||
                   CASE WHEN c.contype='f' THEN c.confdeltype::text ELSE '-' END || '|' ||
                   CASE WHEN c.convalidated THEN 'V' ELSE 'U' END
            FROM pg_constraint c LEFT JOIN pg_class ref ON ref.oid=c.confrelid
            WHERE c.connamespace='public'::regnamespace AND (c.contype <> 'n' OR NOT c.convalidated)
            ORDER BY c.conname
            """, cancellationToken).ConfigureAwait(false);
        var expectedConstraints = new HashSet<string>(ExpectedConstraints, StringComparer.Ordinal);
        if (!RetiredIntakeTablesSchema.ReanalyzePresent(version)) expectedConstraints.Remove("PK_reanalyze_job|p|id|-|-|-|V");
        if (schema.RetiredPractice) expectedConstraints.RemoveWhere(constraint => constraint.StartsWith("PK_mistake_practice|", StringComparison.Ordinal) || constraint.StartsWith("FK_mistake_practice_", StringComparison.Ordinal));
        if (schema.ManagedIntake) expectedConstraints.UnionWith(SourceIntakeCatalog.Constraints);
        if (schema.Targets) expectedConstraints.UnionWith(SourceTargetCatalog.Constraints);
        if (schema.Returns) expectedConstraints.UnionWith(SourceReturnCatalog.Constraints);
        if (schema.Handoffs) expectedConstraints.UnionWith(SourceHandoffCatalog.Constraints);
        if (schema.StorageReferences) expectedConstraints.UnionWith(RetiredStorageReferenceSchema.Constraints);
        if (schema.Archive) expectedConstraints.UnionWith(LegacyArchiveSchema.Constraints);
        if (schema.LegacyReturns) expectedConstraints.UnionWith(LegacyReturnCatalog.Constraints);
        if (schema.LayoutJobs) expectedConstraints.UnionWith(LayoutJobCatalog.Constraints);
        if (RetiredIntakeTablesSchema.IntakePresent(version)) expectedConstraints.Add("PK_product_intake_request|p|request_id|-|-|-|V");
        if (MistakeAnalysisSchema.Present(version))
        {
            expectedConstraints.Add("PK_mistake_analysis|p|mistake_item_id|-|-|-|V");
            expectedConstraints.Add("FK_mistake_analysis_mistake_item|f|mistake_item_id|mistake_item|id|c|V");
        }
        if (schema.Extractions) expectedConstraints.UnionWith(ExtractionSchema.Constraints);
        if (ConversationRemovalSchema.Present(version)) expectedConstraints.UnionWith(ConversationMistakeSchema.Constraints);
        if (schema.Corrections) expectedConstraints.UnionWith(ExtractionCorrectionsSchema.Constraints);
        if (schema.Deletion) expectedConstraints.Add("PK_extraction_deletion|p|job_id|-|-|-|V");
        if (version >= 45) expectedConstraints.UnionWith(ExamReports.Constraints);
        if (version >= 47) expectedConstraints.Add("image_reconciliation_pkey|p|id|-|-|-|V");
        if (version >= 49) expectedConstraints.UnionWith([
            "exam_export_pkey|p|id|-|-|-|V",
            "exam_export_exam_fk|f|student_id,exam_id|student_exam|student_id,id|c|V"]);
        if (version >= 50) expectedConstraints.UnionWith(PaperRecordRevisions.Constraints);
        if (version >= 52) expectedConstraints.UnionWith(ReviewQueueSchema.Constraints);
        if (version >= 55) expectedConstraints.Add("mistake_material_complete|c|material_kind,material_id,material_question_id|-|-|-|V");
        if (version >= 60) expectedConstraints.UnionWith([
            "mistake_review_verdict_object|c|review_verdict|-|-|-|V",
            "mistake_crop_verdict_object|c|crop_verdict|-|-|-|V",
            "mistake_crop_recipe_object|c|crop_recipe|-|-|-|V"]);
        if (version >= 51) expectedConstraints.UnionWith(MaterialAnnotations.Constraints);
        if (version >= 48) expectedConstraints.UnionWith([
            "exam_operation_pkey|p|caller,request_id|-|-|-|V",
            "exam_operation_part_pkey|p|caller,request_id,part_no|-|-|-|V",
            "exam_operation_exam_fk|f|student_id,exam_id|student_exam|student_id,id|c|V",
            "exam_operation_part_fk|f|caller,request_id|exam_operation|caller,request_id|c|V"]);
        if (version >= 46) expectedConstraints.UnionWith([
            "exam_publication_pkey|p|report_id,revision|-|-|-|V",
            "exam_publication_revision_fk|f|report_id,revision|exam_report_revision|report_id,revision|c|V"]);
        if (version >= 43) expectedConstraints.UnionWith([
            "student_exam_annotation_pkey|p|student_id,exam_id,position|-|-|-|V",
            "annotation_exam_fk|f|student_id,exam_id|student_exam|student_id,id|c|V"]);
        if (version >= 42) expectedConstraints.UnionWith([
            "archive_page_use_pkey|p|student_id,page_id,scope|-|-|-|V",
            "archive_page_cursor_pkey|p|kind|-|-|-|V"]);
        if (version >= 41) expectedConstraints.Add("student_worksheet_pkey|p|student_id,caller,id|-|-|-|V");
        if (version >= 40) expectedConstraints.Add("mistake_item_source_exam_fk|f|student_id,source_exam_id|student_exam|student_id,id|a|V");
        if (version >= 57) expectedConstraints.UnionWith(ImageIdentity.Constraints);
        if (version >= 38) expectedConstraints.Add("image_location_pkey|p|handle|-|-|-|V");
        if (version >= 36) expectedConstraints.UnionWith(["worksheet_page_pkey|p|student_id,id|-|-|-|V", "student_exam_pkey|p|student_id,id|-|-|-|V"]);
        if (version >= 23) expectedConstraints.UnionWith(ImageVariantSchema.Constraints);
        if (version >= 32) expectedConstraints.Add("managed_legacy_image_pkey|p|path|-|-|-|V");
        if (version >= 24) expectedConstraints.UnionWith(UnifiedMistakeSchema.Constraints);
        mismatch = Compare("constraint", expectedConstraints, constraints);
        if (mismatch is not null) return Invalid(mismatch);

        if (version >= 6)
            return new SchemaState(version == TargetVersion ? SchemaKind.Ready : SchemaKind.Known, version == TargetVersion, version, "Mistake target schema and history are consistent.");
        if (legacyRuntime)
            return new SchemaState(SchemaKind.LegacyRuntime, false, version,
                "Mistake legacy runtime shape accepted: root_cause replaces InitialCreate.review_comment without a versioned history row.");
        if (misstampedLowercaseIndex)
            return new SchemaState(SchemaKind.MisstampedLowercaseIndex, false, version,
                "Mistake exact three-history text paths and lowercase index shape.");
        if (misstampedTextPaths)
            return new SchemaState(SchemaKind.MisstampedTextPaths, false, version,
                "Mistake exact three-history text paths shape.");
        return new SchemaState(SchemaKind.Known, false, version, $"Mistake known EF migration version {version}.");
    }

    private static SchemaState Invalid(string diagnostic) => new(SchemaKind.Invalid, false, 0,
        $"Mistake database incompatible: {diagnostic} Automatic upgrade does not support this structure; database unchanged.");

    private static string? Compare(string kind, HashSet<string> expected, HashSet<string> actual)
    {
        var missing = expected.Except(actual).Order(StringComparer.Ordinal).FirstOrDefault();
        if (missing is not null) return $"missing {kind} {missing}.";
        var unexpected = actual.Except(expected).Order(StringComparer.Ordinal).FirstOrDefault();
        return unexpected is null ? null : $"unexpected {kind} {unexpected}.";
    }

    private static async Task<HashSet<string>> ReadSetAsync(DbConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = 0;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var rows = new HashSet<string>(StringComparer.Ordinal);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            rows.Add(reader.GetString(0));
        return rows;
    }

    private static HashSet<string> Set(string lines) =>
        lines.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.Ordinal);

    private enum SchemaKind { Empty, Known, LegacyRuntime, MisstampedTextPaths, MisstampedLowercaseIndex, Ready, Invalid }
    private sealed record SchemaState(SchemaKind Kind, bool Target, int Version, string Diagnostic);
}
