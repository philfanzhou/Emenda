using Emenda.Common.Oss;
using Emenda.Host.Services.Images;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Emenda.Service.Tests;

public sealed class ReconciliationScopeTests
{
    [Fact]
    public void PinIsOptionalAndCoversBothEndpointAndBucket()
    {
        var options = new OssOptions { InternalEndpoint = "http://localhost:8333", BucketName = "images" };
        Assert.False(StorageCutover.CheckDestination(options, null));
        Assert.True(StorageCutover.CheckDestination(options, "http://localhost:8333/images"));
        foreach (var other in new[] { "", "http://localhost:8333/other", "https://localhost:8333/images" })
            Assert.Throws<InvalidOperationException>(() => StorageCutover.CheckDestination(options, other));
    }

    [Theory]
    [InlineData("uploads/staging/")]
    [InlineData("emenda/worksheet-archives/")]
    [InlineData("emenda/exam-papers/")]
    [InlineData("emenda/mistake-images/")]
    [InlineData("questions/")]
    [InlineData("audio/")]
    [InlineData("mistakes/worksheets/")]
    public void ExcludesOtherOwners(string prefix)
    {
        Assert.Null(ExtractionReconciler.Identify($"{prefix}{Guid.NewGuid():N}/originals/{Guid.NewGuid():N}.png"));
    }

    [Fact]
    public void OnlyGeneratedNamesInJobNamespacesCanBeRetired()
    {
        var job = Guid.NewGuid();
        var key = $"mistakes/extractions/{job:N}/originals/";
        Assert.Equal((job, true), ExtractionReconciler.Identify(key + $"{Guid.NewGuid():N}.jpg"));
        Assert.Equal((job, true), ExtractionReconciler.Identify(
            $"emenda/analysis-jobs/{job:N}/originals/{Guid.NewGuid():N}_medium.jpg"));
        Assert.Equal((job, false), ExtractionReconciler.Identify(key + "unknown.png"));
        Assert.Null(ExtractionReconciler.Identify(key + "../image.png"));
        Assert.Null(ExtractionReconciler.Identify(key + "%2e%2e/a.png"));
        Assert.Null(ExtractionReconciler.Identify(key + "image\\x.jpg"));
    }
}

public sealed class ImageReconciliationPostgresTests
{
    [Fact]
    public async Task CutoverChecksScopeAndPendingWorkWithoutChangingReceipts()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.CreateContext();
        var files = new Store();
        files.Add(await ReceiptAsync(database));
        await Pass(database, files);
        await StorageCutover.ValidateAsync(db, files.Scope, null, true);
        await Assert.ThrowsAsync<InvalidOperationException>(() => StorageCutover.ValidateAsync(db, "other", null, false));
        await db.Database.ExecuteSqlRawAsync("UPDATE image_reconciliation SET status='preserved'");
        await StorageCutover.ValidateAsync(db, "other", null, true);
        await db.Database.ExecuteSqlRawAsync("INSERT INTO image_variant_task (path, attempts, next_attempt) VALUES ('test',0,now())");
        await Assert.ThrowsAsync<InvalidOperationException>(() => StorageCutover.ValidateAsync(db, files.Scope, null, true));
        await StorageCutover.ValidateAsync(db, files.Scope, null, false);
        Assert.Equal("fixture", await db.Database.SqlQueryRaw<string>("SELECT scope AS \"Value\" FROM image_reconciliation").SingleAsync());
    }

    [Fact]
    public async Task MissingOrDifferentLegacyStoreBlocksActivation()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        await using var db = database.CreateContext();
        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO managed_legacy_image(path,store,sha256,media_type,item_count)
                VALUES ('legacy','source','hash','image/png',1)
            """);
        await StorageCutover.ValidateAsync(db, "main", "source", false);
        await Assert.ThrowsAsync<InvalidOperationException>(() => StorageCutover.ValidateAsync(db, "main", null, false));
        await Assert.ThrowsAsync<InvalidOperationException>(() => StorageCutover.ValidateAsync(db, "main", "other", false));
    }

    [Fact]
    public async Task StorageCommandChecksCurrentSchemaUsingReadOnlyAccessWhilePaused()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings__Emenda"] = database.Connection + ";Options=-c default_transaction_read_only=on",
            ["Oss__MaintenanceMode"] = "true",
            ["Oss__ExpectedImageStore"] = "http://127.0.0.1:19001/emenda-host-tests"
        };
        var check = await HostProcess.RunHostAsync(["--check-storage"], settings);
        Assert.True(check.ExitCode == 0, check.Output);
        Assert.Contains("Emenda storage references and image queues checked", check.Output);
    }

    [Theory]
    [InlineData("--check-storage", "--upgrade-known-db")]
    [InlineData("recover-worksheets", "apply")]
    [InlineData("orient-extraction", "invalid")]
    public async Task StorageCommandNeverFallsThroughToWrites(string command, string argument)
    {
        var result = await HostProcess.RunHostAsync([command, argument],
            new Dictionary<string, string?> { ["Oss__MaintenanceMode"] = "true" });
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains(command switch
        {
            "--check-storage" => "Usage:",
            "orient-extraction" => "command is retired",
            _ => "Maintenance mode blocks"
        }, result.Output);
        Assert.DoesNotContain("DatabaseConnectionSource", result.Output);
    }

    private sealed class Store : IExtractionInventory
    {
        public string Scope => "fixture";
        internal readonly List<ExtractionFile> Objects = [];
        internal readonly List<string> Deleted = [];
        internal bool InvalidLength;
        internal bool FailDelete;
        internal Func<Task>? OnRead;
        internal static readonly byte[] Content = [10, 20, 30];
        internal ExtractionFile Add(Guid id, string? name = null)
        {
            var file = new ExtractionFile($"emenda/analysis-jobs/{id:N}/originals/{name ?? $"{Guid.NewGuid():N}.png"}",
                "\"abcd\"", Content.Length, DateTimeOffset.FromUnixTimeSeconds(1_700_000_000));
            Objects.Add(file);
            return file;
        }
        public Task<List<ExtractionFile>> ListAsync(CancellationToken ct) => Task.FromResult(Objects.ToList());
        public async Task<RecoveryImage> ReadAsync(ExtractionFile file, CancellationToken ct)
        {
            if (OnRead != null) await OnRead();
            return new(InvalidLength ? [] : Content, "image/png");
        }
        public Task DeleteExactAsync(ExtractionFile file, CancellationToken ct)
        {
            if (FailDelete || !Objects.Remove(file)) throw new IOException("Version changed");
            Deleted.Add(file.Key);
            return Task.CompletedTask;
        }
    }

    private static async Task<Guid> ReceiptAsync(PostgresTestDatabase database, int retained = 0)
    {
        var id = Guid.NewGuid();
        await using var db = database.CreateContext();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO extraction_deletion(job_id,admission_hash,source_binding_hash,owner_hash,
                deleted_at,deleted_mistakes,retained_confirmed,status_before_deletion)
            VALUES ({id},repeat('a',64),repeat('b',64),repeat('c',64),now()-interval '12 days',0,{retained},'Succeeded')
            """);
        return id;
    }

    private static async Task<int> Pass(PostgresTestDatabase database, Store store, bool automatic = true)
    {
        await using var db = database.CreateContext();
        return await new ExtractionReconciler(db, store, NullLogger.Instance).RunAsync(automatic, default);
    }

    private static async Task Age(PostgresTestDatabase database)
    {
        await using var db = database.CreateContext();
        await db.Database.ExecuteSqlRawAsync("UPDATE image_reconciliation SET first_seen=now()-interval '8 days'");
    }

    [Fact]
    public async Task AuditAndGracePeriodNeverDeleteAndAConfirmedOrphanHasRecoverableBytes()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var store = new Store();
        var job = await ReceiptAsync(database);
        var orphan = store.Add(job);
        store.Add(Guid.NewGuid()); // No receipt.
        store.Add(await ReceiptAsync(database, 1)); // Confirmed mistake survived.
        store.Add(await ReceiptAsync(database), "manual.png");
        store.Add(await ReceiptAsync(database));
        store.Objects[^1] = store.Objects[^1] with { Modified = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds()).AddDays(-9) };
        Assert.Equal(0, await Pass(database, store));
        Assert.Equal(0, await Pass(database, store));
        await Age(database);
        Assert.Equal(0, await Pass(database, store, false));
        Assert.Equal(1, await Pass(database, store));
        Assert.Equal(0, await Pass(database, store));
        Assert.Equal(orphan.Key, Assert.Single(store.Deleted));
        await using var db = database.CreateContext();
        Assert.Equal(Store.Content, await db.Database.SqlQueryRaw<byte[]>(
            "SELECT backup AS \"Value\" FROM image_reconciliation WHERE status='removed'").SingleAsync());
        Assert.Equal(4, await db.Database.SqlQueryRaw<int>(
            "SELECT count(*)::int AS \"Value\" FROM image_reconciliation WHERE status='review'").SingleAsync());
    }

    [Fact]
    public async Task NewVersionOrDisappearanceResetsTheEntireWindow()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var store = new Store();
        var file = store.Add(await ReceiptAsync(database));
        await Pass(database, store);
        await Age(database);
        store.Objects[0] = file with { ETag = "\"ef12\"" };
        Assert.Equal(0, await Pass(database, store));
        await Age(database);
        store.Objects.Clear();
        await Pass(database, store);
        store.Objects.Add(file);
        Assert.Equal(0, await Pass(database, store));
        Assert.Empty(store.Deleted);
    }

    [Fact]
    public async Task FailedRecoveryReadAndFailedDeleteAreSafeToRetry()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var store = new Store();
        store.Add(await ReceiptAsync(database));
        await Pass(database, store);
        await Age(database);
        store.InvalidLength = true;
        Assert.Equal(0, await Pass(database, store));
        store.InvalidLength = false;
        store.FailDelete = true;
        Assert.Equal(0, await Pass(database, store));
        Assert.Empty(store.Deleted);
        store.FailDelete = false;
        Assert.Equal(1, await Pass(database, store));
    }

    [Fact]
    public async Task LateAliasToAnotherSizeBlocksFinalDeleteAndLegacyMappingsRemainIntact()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var store = new Store();
        var job = await ReceiptAsync(database);
        var file = store.Add(job);
        await Pass(database, store);
        await Age(database);
        store.OnRead = async () =>
        {
            await using var other = database.CreateContext();
            var alias = file.Key.Replace("emenda/analysis-jobs/", "mistakes/extractions/");
            await other.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO image_location(handle,target,source,ready,retire)
                VALUES('legacy-handle','legacy-target',{alias},true,false)
                """);
        };
        Assert.Equal(0, await Pass(database, store));
        store.OnRead = null;
        Assert.Equal(0, await Pass(database, store));
        Assert.Empty(store.Deleted);
        await using var db = database.CreateContext();
        Assert.Equal(1, await db.Database.SqlQueryRaw<int>(
            "SELECT count(*)::int AS \"Value\" FROM image_location WHERE handle='legacy-handle'").SingleAsync());
    }

    [Fact]
    public async Task ListingAcrossChunksProducesTheSameTrackedRows()
    {
        await using var database = await PostgresTestDatabase.CreateAsync();
        var store = new Store();
        var job = await ReceiptAsync(database);
        var files = Enumerable.Range(0, 503).Select(_ => store.Add(job)).ToArray();
        Assert.Equal(0, await Pass(database, store));
        await using (var db = database.CreateContext())
        {
            Assert.Equal(files.Length, await db.Database.SqlQueryRaw<int>(
                "SELECT count(*)::int AS \"Value\" FROM image_reconciliation WHERE status='waiting'").SingleAsync());
            Assert.Equal(files.Length, await db.Database.SqlQueryRaw<int>(
                "SELECT count(*)::int AS \"Value\" FROM image_reconciliation WHERE status='waiting' AND first_seen=last_seen").SingleAsync());
        }
        store.Objects[0] = files[0] with { ETag = "\"changed\"" };
        store.Objects.RemoveAt(1);
        Assert.Equal(0, await Pass(database, store));
        await using (var db = database.CreateContext())
        {
            Assert.Equal(files.Length - 1, await db.Database.SqlQueryRaw<int>(
                "SELECT count(*)::int AS \"Value\" FROM image_reconciliation WHERE status='waiting'").SingleAsync());
            Assert.Equal(1, await db.Database.SqlQuery<int>(
                $"SELECT count(*)::int AS \"Value\" FROM image_reconciliation WHERE path={files[0].Key}").SingleAsync());
        }
    }
}
