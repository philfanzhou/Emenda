using Emenda.Common.Oss;
using Emenda.Database;
using Emenda.Host.Services.Images;
using Emenda.Database.Entities;
using Emenda.Service.Intake;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Emenda.Host.Services.Extraction;

public sealed partial class ExtractionService(
    DbContextOptions<MistakeDbContext> databaseOptions, IOssService oss,
    IQuestionAnalysisClient analysis, Layout.ILayoutDetectionClient layout,
    IOptions<ExtractionOptions> options, ILogger<ExtractionService> logger, IStudentOriginals? studentOriginals = null, ImageProcessing.OrientationFiles? orientation = null) : IExtractionService, IExtractionDeletionService
{
    private const string AdministratorOwner = "admin:";
    private static string Owner(ExtractionAccess access) => access.Administrator ? AdministratorOwner : "caller:" + access.Caller;

    /// <summary>The lowest page number a listing request may carry.</summary>
    private const int MinPage = 1;

    /// <summary>The highest page number a listing request may carry.</summary>
    private const int MaxPage = 100000;

    /// <summary>The longest student identifier a listing request may filter by.</summary>
    private const int MaxStudentIdLength = 36;

    /// <summary>The number of rows one listing page carries.</summary>
    private const int PageSize = 20;

    /// <summary>Rejects a page number or student identifier outside the accepted bounds.</summary>
    private static void EnsureValidPage(int page, string? studentId)
    {
        if (page is < MinPage or > MaxPage || studentId?.Length > MaxStudentIdLength)
            throw new ExtractionException("invalid_request");
    }

    private MistakeDbContext Open() => new(databaseOptions);
    private static Task LockAsync(MistakeDbContext db, string key, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({Payload.LockKey(key)})", ct);
    private static Task<DateTimeOffset> NowAsync(MistakeDbContext db, CancellationToken ct) =>
        db.Database.SqlQuery<DateTimeOffset>($"SELECT clock_timestamp() AS \"Value\"").SingleAsync(ct);
    private static List<ExtractionSource> Sources(ExtractionJobEntity job) => Sources(job, job.SourcesJson);

    private static List<ExtractionSource> Sources(ExtractionJobEntity job, string json)
    {
        var sources = Payload.Read<List<ExtractionSource>>(json);
        foreach (var source in sources)
        {
            if (StudentOriginalReference.From(source.Path) is { } shared) shared.CheckOwner(job.Id, job.StudentId);
            else if (!IsJobObjectPath(job.Id, source.Path) && !IsExamSource(job.StudentId, source) && source.Path != PagePath(job.StudentId, source.Sha256, source.ContentType)) throw StudentOriginalReference.Invalid();
        }
        return sources;
    }

    private static async Task<ExtractionJobEntity> FindAsync(MistakeDbContext db, ExtractionAccess access,
        Guid id, CancellationToken ct, bool readArchived = false)
    {
        var job = await db.ExtractionJobs.SingleOrDefaultAsync(j => j.Id == id, ct);
        if (job is null || !access.Administrator && job.Caller != Owner(access))
            throw new ExtractionException("not_found", 404);
        if (job.Status == "Archived" && !(readArchived && access.Administrator))
            throw new ExtractionException(access.Administrator ? "job_archived" : "not_found", access.Administrator ? 409 : 404);
        return job;
    }

    private sealed record UploadImageIdentity(string ContentType, string Hash);
    private sealed record SnapshotRow(Guid JobId, string SnapshotJson);
    private sealed record ReanalysisStatusRow(Guid JobId, string Status);

    private static string LegacyPayloadHash(string studentId, int grade, List<UploadImageIdentity> images) =>
        Payload.HashJson(new { StudentId = studentId, Grade = grade, Images = images });

    private static string SourceBindingHash(string owner, string sourceKey) => Payload.HashJson(new { owner, sourceKey });

    // The images-only route keeps the start mode chosen at creation in its internal source key, so a replay that
    // resumes a Staging upload cannot change it. The colon keeps these keys outside the caller-supplied alphabet.
    private const string ExamKeyPrefix = "images-manual:exam:";
    private const string ManualImagesKeyPrefix = "images-manual:";
    private static string ImagesSourceKey(Guid jobId, bool manualStart, bool references) => (manualStart ? ManualImagesKeyPrefix : "images:") + (references ? "pages:" : "") + jobId.ToString("N");
    private static bool StartsManually(ExtractionJobEntity job) => job.SourceKey.StartsWith(ManualImagesKeyPrefix, StringComparison.Ordinal);

    private static Task LockAdmissionAsync(MistakeDbContext db, string studentId, CancellationToken ct) =>
        LockAsync(db, "extraction-student-content:" + studentId, ct);

    public Task<ExtractionJobView> SubmitAsync(ExtractionAccess access, ExtractionUpload upload, CancellationToken ct = default)
    {
        Rules.ValidateUpload(upload);
        return SubmitCoreAsync(access, upload.StudentId, upload.Grade, upload.SourceKey, upload.Images, false, ct);
    }

    public Task<ExtractionJobView> SubmitImagesAsync(ExtractionAccess access, string studentId,
        List<ExtractionImage> images, CancellationToken ct = default) => SubmitImagesAsync(access, studentId, images, false, ct);

    /// <param name="manualStart">Keeps the stored job in AwaitingStart until <see cref="StartAsync"/> queues it.</param>
    public Task<ExtractionJobView> SubmitImagesAsync(ExtractionAccess access, string studentId,
        List<ExtractionImage> images, bool manualStart, CancellationToken ct = default)
    {
        Rules.ValidateImages(studentId, images);
        return SubmitCoreAsync(access, studentId, null, null, images, manualStart, ct);
    }

    public async Task<ExtractionJobView> SubmitPagesAsync(ExtractionAccess access, string studentId, Guid[]? ids,
        bool manualStart, CancellationToken ct, Guid? exam = null, Guid? worksheet = null)
    {
        if (ids is not { Length: >= 1 and <= Rules.MaxWorksheetPages } || ids.Contains(Guid.Empty))
            throw new ExtractionException("invalid_page_reference");
        if (!options.Value.IsConfigured) throw new ExtractionException("extraction_disabled", 503);
        await using var db = Open();
        var pages = await ResolvePagesAsync(db, studentId, ids, ct);
        var sourceKey = worksheet.HasValue ? $"images-manual:worksheet:{Payload.Identity($"{studentId}:{worksheet:N}"):N}" :
            exam is Guid id ? ExamKeyPrefix + Payload.Identity($"{studentId}:{id:N}").ToString("N") : null;
        return await SubmitCoreAsync(access, studentId, null, sourceKey, [], manualStart, ct, pages, exam, worksheet);
    }

    private async Task<ExtractionJobView> SubmitCoreAsync(ExtractionAccess access, string studentId, int? grade,
        string? suppliedSourceKey, List<ExtractionImage> images, bool manualStart, CancellationToken ct, WorksheetPage[]? pages = null, Guid? exam = null, Guid? worksheet = null)
    {
        if (string.IsNullOrWhiteSpace(access.Caller)) throw new ExtractionException("caller_required", 401);
        var owner = Owner(access);
        var identity = pages?.Select(p => new UploadImageIdentity(p.ContentType, p.Sha256)).ToList()
            ?? images.Select(i => new UploadImageIdentity(i.ContentType, Payload.HashBytes(i.Content))).ToList();
        var contentHash = Payload.HashJson(new { StudentId = studentId, Images = identity.Select(i => i.Hash) });
        // Earlier SourcesJson removes duplicate pages and later includes supplements. Only the
        // original payload digest can identify the exact historical input with multiplicity/order.
        var legacyHashes = Enumerable.Range(1, 12).Select(g => LegacyPayloadHash(studentId, g, identity)).ToArray();
        var payloadHash = grade.HasValue ? legacyHashes[grade.Value - 1] : contentHash;
        var turns = new List<int>();
        var managed = grade is null && studentOriginals?.Enrolled(studentId) == true;
        if (orientation != null && pages == null && !managed && suppliedSourceKey?.StartsWith(MarkingPrefix, StringComparison.Ordinal) != true)
        {
            var normalized = new List<ExtractionImage>();
            foreach (var image in images)
                normalized.Add(await orientation.PrepareAsync($"job:{studentId}",image,ct,turns.Add));
            images = normalized;
        }
        Guid jobId;
        await using (var db = Open())
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            await LockAdmissionAsync(db, studentId, ct);
            // An explicit caller key identifies a particular submission, even after deletion.
            // The images-only route deduplicates against live jobs so the photos can be submitted again.
            if (suppliedSourceKey is not null)
            {
                await LockAsync(db, $"extraction-source:{owner}:{suppliedSourceKey}", ct);
                var bindingHash = SourceBindingHash(owner, suppliedSourceKey);
                var deleted = await db.ExtractionDeletions.Where(d => d.SourceBindingHash == bindingHash)
                    .Select(d => d.AdmissionHash).FirstOrDefaultAsync(ct);
                if (deleted == contentHash || deleted == payloadHash)
                    throw new ExtractionException("job_deleted", 410);
                if (deleted is not null) throw new ExtractionException("source_conflict", 409);
            }
            var existing = suppliedSourceKey is null
                ? await db.ExtractionJobs.Where(j => j.Caller == owner && j.StudentId == studentId && j.Status != "Archived" &&
                    !j.SourceKey.StartsWith(MarkingPrefix) && !j.SourceKey.StartsWith(ExamKeyPrefix) && !j.SourceKey.StartsWith("images-manual:worksheet:") && (j.ContentHash == contentHash || j.ContentHash == null && legacyHashes.Contains(j.PayloadHash)))
                    .OrderBy(j => j.CreatedAt).ThenBy(j => j.Id).FirstOrDefaultAsync(ct)
                : await db.ExtractionJobs.SingleOrDefaultAsync(j => j.Caller == owner && j.SourceKey == suppliedSourceKey, ct);
            if (existing is not null)
            {
                if (suppliedSourceKey is not null && existing.PayloadHash != payloadHash)
                    throw new ExtractionException("source_conflict", 409);
                if (existing.Status == "Archived") throw new ExtractionException("job_archived", 410);
                jobId = existing.Id;
                if (existing.Status != "Staging") return await ViewAsync(db, existing, null, ct);
            }
            else
            {
                if (!options.Value.IsConfigured && suppliedSourceKey?.StartsWith(MarkingPrefix, StringComparison.Ordinal) != true)
                    throw new ExtractionException("extraction_disabled", 503);
                jobId = Guid.NewGuid();
                var originals = new List<ExtractionSource>();
                for (var i = 0; i < identity.Count; i++)
                {
                    var input = identity[i];
                    if (originals.Any(s => MatchesInput(s, input.Hash, input.ContentType))) continue;
                    if (pages != null)
                    {
                        var page = pages[i];
                        var sourceId = Guid.NewGuid();
                        var path = exam is Guid archive ? ImageLayout.ExamPage(studentId, archive, page.ImageId, page.ContentType)
                            : $"{JobStoragePrefix(jobId)}originals/{sourceId:N}.{(page.ContentType == "image/png" ? "png" : "jpg")}";
                        originals.Add(new(sourceId, path, page.ContentType, page.Length, page.Sha256, page.Width, page.Height, page.Orientation)
                            { OrientationChecked = orientation != null, PageUploadDigest = page.UploadDigest });
                        continue;
                    }
                    // Only the assertion-verified images route can enroll a shared original.
                    string PathFor(Guid sourceId, string type) => grade is null && studentOriginals?.Enrolled(studentId) == true
                        ? new StudentOriginalReference(studentId, jobId, false, Guid.Empty).Receipt
                        : $"mistakes/extractions/{jobId:N}/originals/{sourceId:N}.{(type == "image/png" ? "png" : "jpg")}";
                    var upload = images[i];
                    var normalizedHash = Payload.HashBytes(upload.Content);
                    var described = DescribeUpload(upload, normalizedHash, PathFor, orientation != null && managed);
                    if (orientation != null && !managed)
                        described = described with { OrientationChecked = true,
                            UploadRotation = normalizedHash == input.Hash ? null : new(input.Hash,input.ContentType,turns[i]) };
                    originals.Add(described);
                }
                var now = await NowAsync(db, ct);
                db.ExtractionJobs.Add(new() { Id = jobId, Caller = owner, SourceKey = suppliedSourceKey ?? ImagesSourceKey(jobId, manualStart, pages != null),
                    PayloadHash = payloadHash, ContentHash = contentHash, StudentId = studentId, Grade = grade,
                    SourcesJson = Payload.Serialize(originals), CreatedAt = now, UpdatedAt = now, Status = "Staging" });
                db.ExtractionObjects.AddRange(originals.Where(s => IsJobObjectPath(jobId, s.Path)).Select(s => new ExtractionObjectEntity
                    { JobId = jobId, Path = s.Path, Pending = true, NextAttempt = now }));
                await db.SaveChangesAsync(ct);
                if (worksheet is Guid worksheetId)
                {
                    var bound = await db.Database.ExecuteSqlInterpolatedAsync($"""
                        UPDATE student_worksheet SET analysis_job={jobId}
                        WHERE student_id={studentId} AND caller={owner} AND id={worksheetId}
                          AND analysis_job IS NULL AND pages={pages!.Select(p => p.ImageId).ToArray()}
                        """, ct);
                    if (bound != 1) throw new ExtractionException("analysis_binding_changed", 409);
                }
                if (exam is Guid examId)
                {
                    var bound = await db.Database.ExecuteSqlInterpolatedAsync($"""
                        UPDATE student_exam SET analysis_job={jobId}
                        WHERE student_id={studentId} AND id={examId} AND analysis_job IS NULL
                        """, ct);
                    if (bound != 1) throw new ExtractionException("analysis_binding_changed", 409);
                }
            }
            await tx.CommitAsync(ct);
        }
        if (!options.Value.IsConfigured && suppliedSourceKey?.StartsWith(MarkingPrefix, StringComparison.Ordinal) != true)
            throw new ExtractionException("extraction_disabled", 503);
        // The immutable payload binding survives storage failure or a lost upload response.
        await using var jobLock = await SerializeJobAsync(jobId, ct);
        await using var staged = Open();
        var job = await staged.ExtractionJobs.SingleOrDefaultAsync(j => j.Id == jobId, ct)
            ?? throw new ExtractionException("job_deleted", 410);
        if (job.Status == "Archived") throw new ExtractionException("job_archived", 410);
        if (job.Status != "Staging") return await ViewAsync(staged, job, null, ct);
        var sources = Sources(job);
        for (var i = 0; i < sources.Count; i++)
        {
            var source = sources[i];
            if (IsWorksheetPath(source.Path)) continue;
            var index = identity.FindIndex(input => MatchesInput(source, input.Hash, input.ContentType));
            var bytes = pages == null ? images[index].Content :
                await VerifiedSourceAsync(PageSource(studentId, pages[index]), ct);
            sources[i] = await StoreSourceAsync(source, bytes, ct);
            if (sources[i] != source)
            {
                job.SourcesJson = Payload.Serialize(sources);
                await staged.SaveChangesAsync(ct);
            }
        }
        await using var queue = Open();
        await using var queued = await queue.Database.BeginTransactionAsync(ct);
        await LockAsync(queue, jobId.ToString(), ct);
        var current = await FindAsync(queue, access, jobId, ct);
        if (current.Status == "Staging")
        {
            await queue.ExtractionObjects.Where(o => o.JobId == jobId).ExecuteUpdateAsync(set => set.SetProperty(o => o.Pending, false), ct);
            // A resumed Staging upload keeps the start mode of the request that created it.
            current.Status = StartsManually(current) ? "AwaitingStart" : "Queued";
            current.UpdatedAt = await NowAsync(queue, ct);
            await queue.SaveChangesAsync(ct);
            if (pages != null && exam == null) await BindJobReceiptsAsync(queue, studentId, pages, Sources(current), ct);
            // Display variants for the stored originals are produced by the background backlog.
            await ImageVariantSchema.EnqueueAsync(queue, Sources(current).Select(s => s.Path), ct);
        }
        await queued.CommitAsync(ct);
        return await ViewAsync(queue, current, null, ct);
    }

    public async Task<List<ExtractionJobView>> ListAsync(ExtractionAccess access, string? studentId, int page = 1, CancellationToken ct = default)
    {
        EnsureValidPage(page, studentId);
        await using var db = Open();
        await using var snapshot = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        var owner = Owner(access);
        var query = db.ExtractionJobs.Where(j => access.Administrator || (j.Caller == owner && j.Status != "Archived"));
        if (!string.IsNullOrWhiteSpace(studentId)) query = query.Where(j => j.StudentId == studentId);
        var jobs = await query.OrderByDescending(j => j.CreatedAt).ThenBy(j => j.Id).Skip((page - 1) * PageSize).Take(PageSize).ToListAsync(ct);
        if (jobs.Count == 0) return [];
        var jobIds = jobs.Select(j => j.Id).ToArray();
        var versioned = jobs.Where(j => j.Version > 0).ToArray();
        var versionedIds = versioned.Select(j => j.Id).ToArray();

        // Load the page's view inputs with a fixed number of set-based statements; the previous per-job
        // ViewAsync loop cost about four round trips per job inside this transaction.
        var snapshotRows = versioned.Length == 0 ? [] : await db.Database.SqlQuery<SnapshotRow>($"""
            SELECT r.job_id AS "JobId", image_document(r.snapshot_json,false)::text AS "SnapshotJson"
            FROM extraction_revision r
            JOIN unnest({versionedIds}::uuid[], {versioned.Select(j => j.Version).ToArray()}::int[]) AS v(job_id, version)
                ON r.job_id = v.job_id AND r.version = v.version
            """).ToListAsync(ct);
        var snapshotJson = snapshotRows.ToDictionary(row => row.JobId, row => row.SnapshotJson);
        var rawSnapshots = versioned.ToDictionary(job => job.Id, job => Payload.Read<ExtractionSnapshot>(
            snapshotJson.TryGetValue(job.Id, out var json) ? json : throw new InvalidOperationException("Extraction snapshot is missing.")));
        var itemIds = rawSnapshots.Values.SelectMany(s => s.Questions).Where(q => q.ItemId.HasValue)
            .Select(q => q.ItemId!.Value).Distinct().ToArray();
        var existingItems = itemIds.Length == 0 ? [] : (await db.ActiveMistakes.AsNoTracking()
            .Where(item => itemIds.Contains(item.Id)).Select(item => item.Id).ToListAsync(ct)).ToHashSet();
        var questionIds = rawSnapshots.Values.SelectMany(s => s.Questions).Select(q => q.Question.Id).Distinct().ToArray();
        var pendingSupplements = questionIds.Length == 0 ? [] : await db.ExtractionSupplements.AsNoTracking()
            .Where(supplement => questionIds.Contains(supplement.QuestionId) && supplement.Status == "Requested").ToListAsync(ct);
        var supplementByQuestion = pendingSupplements.ToDictionary(supplement => supplement.QuestionId);
        var snapshots = rawSnapshots.ToDictionary(pair => pair.Key, pair => new ExtractionSnapshot(pair.Value.Questions.Select(q =>
        {
            var current = q.ItemId.HasValue && !existingItems.Contains(q.ItemId.Value)
                ? q with { ItemDeleted = true, Images = [], PrimaryImage = null, ImageWarning = null } : q;
            return current with { Supplement = supplementByQuestion.TryGetValue(q.Question.Id, out var supplement)
                ? SupplementView(supplement) : null };
        }).ToList()));
        var versionRows = await db.ExtractionRevisions.AsNoTracking().Where(revision => jobIds.Contains(revision.JobId))
            .OrderByDescending(revision => revision.Version)
            .Select(revision => new { revision.JobId, revision.Version, revision.RequestKey, revision.Actor,
                revision.Reason, revision.Model, revision.CreatedAt }).ToListAsync(ct);
        var versionsByJob = versionRows.GroupBy(row => row.JobId).ToDictionary(group => group.Key,
            group => group.OrderByDescending(row => row.Version).Select(row => new ExtractionVersionView(row.Version,
                row.RequestKey, row.Actor, row.Reason, row.Model, row.CreatedAt)).ToList());
        var activities = versionedIds.Length == 0 ? [] : await db.Database.SqlQuery<ReanalysisStatusRow>($"""
            SELECT DISTINCT ON (p.job_id) p.job_id AS "JobId", p.status AS "Status"
            FROM extraction_proposal p
            WHERE p.job_id = ANY({versionedIds})
              AND (p.status LIKE {ReanalysisPrefix + "%"} OR p.status LIKE {AdjustmentPrefix + "%"})
            ORDER BY p.job_id, p.created_at DESC, p.id DESC
            """).ToListAsync(ct);
        var activityByJob = activities.ToDictionary(row => row.JobId, row => ParseReanalysisStatus(row.Status));

        return jobs.Select(job =>
        {
            var viewSnapshot = job.Version == 0 ? new ExtractionSnapshot([]) : snapshots[job.Id];
            var activity = job.Version > 0 && activityByJob.TryGetValue(job.Id, out var status) ? status : default;
            return ComposeView(job, job.Version, false, viewSnapshot,
                versionsByJob.TryGetValue(job.Id, out var versions) ? versions : [], activity);
        }).ToList();
    }

    public async Task<ExtractionJobView> GetAsync(ExtractionAccess access, Guid id, CancellationToken ct = default)
    {
        await using var db = Open();
        await using var snapshot = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        var job = await FindAsync(db, access, id, ct, readArchived: true);
        var view = await ViewAsync(db, job, null, ct);
        if (!access.Administrator) return view;
        var withdrawals = await db.ExtractionRevisions.AsNoTracking().Where(r => r.JobId == id && r.WithdrawalJson != null)
            .OrderBy(r => r.Version).Select(r => new { r.Version, r.RequestKey, r.Actor, r.CreatedAt, r.WithdrawalJson }).ToListAsync(ct);
        return view with { Withdrawals = withdrawals.Select(r => new ExtractionWithdrawalView(r.Version - 1,
            r.RequestKey, r.Actor, r.CreatedAt, Payload.Read<ExtractionQuestionView>(r.WithdrawalJson!))).ToList() };
    }

    public async Task<ExtractionSnapshot> GetVersionAsync(ExtractionAccess access, Guid id, int version, CancellationToken ct = default)
    {
        await using var db = Open();
        await using var snapshot = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        var job = await FindAsync(db, access, id, ct, readArchived: true);
        if (version != job.Version) throw new ExtractionException("version_retired", 410);
        var row = await db.ExtractionRevisions.AsNoTracking().SingleOrDefaultAsync(r => r.JobId == id && r.Version == version, ct)
            ?? throw new ExtractionException("version_not_found", 404);
        return await WithDeletionStateAsync(db, Payload.Read<ExtractionSnapshot>(row.SnapshotJson), ct);
    }

    private static async Task<ExtractionSnapshot> WithDeletionStateAsync(MistakeDbContext db, ExtractionSnapshot snapshot, CancellationToken ct,
        bool includeSupplements = false, bool includeWithdrawn = false)
    {
        var ids = snapshot.Questions.Where(q => q.ItemId.HasValue).Select(q => q.ItemId!.Value).ToArray();
        var items = includeWithdrawn ? db.MistakeItems : db.ActiveMistakes;
        var existing = (await items.AsNoTracking().Where(i => ids.Contains(i.Id)).Select(i => i.Id).ToListAsync(ct)).ToHashSet();
        var questionIds = snapshot.Questions.Select(q => q.Question.Id).ToArray();
        var pending = includeSupplements ? await db.ExtractionSupplements.AsNoTracking()
            .Where(s => questionIds.Contains(s.QuestionId) && s.Status == "Requested").ToListAsync(ct) : [];
        return new(snapshot.Questions.Select(q =>
        {
            var current = q.ItemId.HasValue && !existing.Contains(q.ItemId.Value) ? q with { ItemDeleted = true, Images = [], PrimaryImage = null, ImageWarning = null } : q;
            var supplement = pending.SingleOrDefault(s => s.QuestionId == q.Question.Id);
            return current with { Supplement = supplement is null ? null : SupplementView(supplement) };
        }).ToList());
    }

    private static async Task<ExtractionJobView> ViewAsync(MistakeDbContext db, ExtractionJobEntity job, int? version, CancellationToken ct)
    {
        var selected = version ?? job.Version;
        var superseded = selected != job.Version;
        var snapshot = superseded ? new ExtractionSnapshot([])
            : await CurrentSnapshotAsync(db, job, ct, includeSupplements: true, includeWithdrawn: false);
        var versions = await db.ExtractionRevisions.AsNoTracking().Where(r => r.JobId == job.Id).OrderByDescending(r => r.Version)
            .Select(r => new ExtractionVersionView(r.Version, r.RequestKey, r.Actor, r.Reason, r.Model, r.CreatedAt)).ToListAsync(ct);
        var activity = job.Version > 0 ? await LatestReanalysisStatusAsync(db, job.Id, ct) : default;
        return ComposeView(job, selected, superseded, snapshot, versions, activity);
    }

    private static ExtractionJobView ComposeView(ExtractionJobEntity job, int selected, bool superseded,
        ExtractionSnapshot snapshot, List<ExtractionVersionView> versions, (string? Status, string? Scope) activity) =>
        new(job.Id, job.StudentId, job.Grade ?? 0, job.Status, selected, job.Attempt, job.ErrorCode,
            job.CreatedAt, job.UpdatedAt, Sources(job), snapshot.Questions.Where(q => !q.Question.Dismissed).ToList(), versions)
        {
            ArchivedAt = job.ArchivedAt,
            ReanalysisStatus = activity.Status, ReanalysisScope = activity.Scope,
            Superseded = superseded,
            DismissedQuestions = snapshot.Questions.Where(q => q.Question.Dismissed).ToList()
        };

    private static (string? Status, string? Scope) ParseReanalysisStatus(string? status) =>
        status is null ? (null, null)
        : status.StartsWith(AdjustmentPrefix, StringComparison.Ordinal)
            ? (status[AdjustmentPrefix.Length..], "question")
            : (status[ReanalysisPrefix.Length..], "upload");

    public async Task<ExtractionJobView> StartAsync(ExtractionAccess access, Guid id, CancellationToken ct = default)
    {
        await using var db = Open();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockAsync(db, id.ToString(), ct);
        var job = await FindAsync(db, access, id, ct);
        // Any later state means the job was already started, so a repeated request replays the current job.
        if (job.Status == "Staging" || job.SourceKey.StartsWith(MarkingPrefix, StringComparison.Ordinal))
            throw new ExtractionException("start_not_available", 409);
        var started = job.Status == "AwaitingStart";
        if (started)
        {
            if (!options.Value.IsConfigured) throw new ExtractionException("extraction_disabled", 503);
            job.Status = "Queued";
            job.UpdatedAt = await NowAsync(db, ct);
            await db.SaveChangesAsync(ct);
        }
        var view = await ViewAsync(db, job, null, ct);
        await tx.CommitAsync(ct);
        if (started && access.Administrator)
            logger.LogInformation("Administrator {Actor} started extraction {JobId}", access.Actor, id);
        return view;
    }

    public async Task<ExtractionJobView> RetryAsync(ExtractionAccess access, Guid id, ExtractionRetryRequest request, CancellationToken ct = default)
    {
        if (request.RequestKey == Guid.Empty) throw new ExtractionException("invalid_request");
        await using var db = Open();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockAsync(db, id.ToString(), ct);
        var job = await FindAsync(db, access, id, ct);
        var keys = Payload.Read<List<Guid>>(job.RetryKeysJson);
        var newRequest = !keys.Contains(request.RequestKey);
        if (newRequest)
        {
            if (!options.Value.IsConfigured) throw new ExtractionException("extraction_disabled", 503);
            if (job.Status != "Failed" || job.Version != 0) throw new ExtractionException("retry_not_available", 409);
            if (!access.Administrator && job.Attempt >= Rules.MaxAttempts) throw new ExtractionException("attempts_exhausted", 409);
            keys.Add(request.RequestKey);
            job.RetryKeysJson = Payload.Serialize(keys);
            job.LastRetryKey = request.RequestKey;
            job.Status = "Queued";
            job.ErrorCode = null;
            job.UpdatedAt = await NowAsync(db, ct);
            await db.SaveChangesAsync(ct);
        }
        var view = await ViewAsync(db, job, null, ct);
        await tx.CommitAsync(ct);
        if (newRequest && access.Administrator)
            logger.LogInformation("Administrator {Actor} queued extraction retry {RequestKey} for {JobId} after {Attempt} attempts", access.Actor, request.RequestKey, id, job.Attempt);
        return view;
    }
}
