using System.Text.Json;
using Npgsql;

namespace ImageProcessing;

internal sealed class OrientationQueue(string connection, int leaseSeconds)
{
    public async Task<ImageAttempt?> ClaimAsync(CancellationToken ct, DateTime? probeSince = null)
    {
        await using var db = new NpgsqlConnection(connection);
        await db.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            WITH due AS (
                SELECT i.image_id FROM image i
                WHERE ((orientation_status IN ('pending','retry') AND next_retry_at<=now())
                    OR (orientation_status='processing' AND processing_until<=now())
                    OR (orientation_status='retry' AND last_error IN ('service','authentication') AND last_failure_at>=@probe))

                ORDER BY next_retry_at,orientation_started LIMIT 1 FOR UPDATE SKIP LOCKED
            )
            UPDATE image i SET orientation_status='processing',orientation_attempt=gen_random_uuid(),
                processing_until=clock_timestamp()+make_interval(secs=>@lease)
            FROM due,image_file f WHERE i.image_id=due.image_id AND f.file_id=i.current_file_id
            RETURNING i.image_id,f.file_id,i.revision,f.object_key,f.content_sha256,i.orientation_attempt,
                      i.orientation_operation,i.retry_count,i.requested_degrees
            """, db);
        cmd.Parameters.AddWithValue("probe",probeSince ?? DateTime.SpecifyKind(DateTime.MaxValue,DateTimeKind.Utc));
        cmd.Parameters.AddWithValue("lease", leaseSeconds);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? new(r.GetGuid(0),r.GetGuid(1),r.GetInt64(2),r.GetString(3),r.GetString(4),
            r.GetGuid(5),r.GetGuid(6),r.GetInt32(7),r.IsDBNull(8) ? null : r.GetInt16(8)) : null;
    }

    private static NpgsqlCommand Guarded(NpgsqlConnection db, ImageAttempt a, string update)
    {
        var cmd = new NpgsqlCommand(update + """
             WHERE image_id=@id AND current_file_id=@file AND revision=@revision
             AND orientation_status='processing' AND orientation_attempt=@token
             AND orientation_operation=@operation AND processing_until>clock_timestamp()
             AND EXISTS(SELECT FROM image_file WHERE file_id=@file AND content_sha256=@digest)

            """, db);
        cmd.Parameters.AddWithValue("id", a.Id);
        cmd.Parameters.AddWithValue("file", a.File);
        cmd.Parameters.AddWithValue("revision", a.Revision);
        cmd.Parameters.AddWithValue("digest", a.Digest);
        cmd.Parameters.AddWithValue("token", a.Token);
        cmd.Parameters.AddWithValue("operation", a.Operation);
        return cmd;
    }

    internal async Task<(long,long,long,long,long)> SnapshotAsync(CancellationToken ct)
    {
        await using var db = new NpgsqlConnection(connection);
        await db.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            SELECT count(*),coalesce(extract(epoch from now()-min(orientation_started)),0)::bigint,
                count(*) FILTER (WHERE processing_until<=now()),
                (SELECT count(*) FROM image WHERE orientation_status='failed'),
                (SELECT count(*) FROM image_file WHERE retired_at<now()-interval '24 hours')
            FROM image i WHERE orientation_status IN ('pending','retry','processing')

            """,db);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        await r.ReadAsync(ct);
        return (r.GetInt64(0),r.GetInt64(1),r.GetInt64(2),r.GetInt64(3),r.GetInt64(4));
    }

    internal static int Delay(int retries) => retries switch { 0=>5, 1=>15, 2=>30, 3=>60, 4=>300, _=>900 };

    public async Task FailAsync(ImageAttempt a, OrientationError error, CancellationToken ct)
    {
        bool invalid = error.Message == "invalid-image";
        bool count = !invalid && error.Message is not ("busy" or "authentication");
        int wait = count ? Delay(a.Retries) : Math.Max(2,error.Wait);
        await using var db = new NpgsqlConnection(connection);
        await db.OpenAsync(ct);
        await using var cmd = Guarded(db,a,"""
            UPDATE image SET orientation_status=@state,processing_until=NULL,last_error=@error,last_failure_at=clock_timestamp(),
              retry_count=retry_count+@count,next_retry_at=now()+make_interval(secs=>@wait+random())
            """);
        cmd.Parameters.AddWithValue("state",invalid ? "failed" : "retry");
        cmd.Parameters.AddWithValue("error",error.Message);
        cmd.Parameters.AddWithValue("count",count ? 1 : 0);
        cmd.Parameters.AddWithValue("wait",wait);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task RecoverAsync(DateTime since, CancellationToken ct)
    {
        await using var db = new NpgsqlConnection(connection);
        await db.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            UPDATE image SET next_retry_at=now() WHERE orientation_status='retry'
            AND last_error IN ('service','authentication') AND last_failure_at>=@since
            """, db);
        cmd.Parameters.AddWithValue("since",since);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<bool> CompleteAsync(ImageAttempt a, OrientationResult result, Guid? candidate, CancellationToken ct)
    {
        await using var db = new NpgsqlConnection(connection);
        await db.OpenAsync(ct);
        await using var tx = await db.BeginTransactionAsync(ct);
        await using var cmd = Guarded(db,a,"""
            UPDATE image SET orientation_status='complete',processing_until=NULL,last_error=NULL,
              next_retry_at=NULL,orientation_result=@result::jsonb,
              current_file_id=@next,revision=revision+@change
            """);
        cmd.Parameters.AddWithValue("result",JsonSerializer.Serialize(result,JsonSerializerOptions.Web));
        cmd.Parameters.AddWithValue("next",candidate ?? a.File);
        cmd.Parameters.AddWithValue("change",candidate.HasValue ? 1 : 0);
        if (await cmd.ExecuteNonQueryAsync(ct) != 1) return false;
        if (candidate.HasValue)
        {
            await using var publish = new NpgsqlCommand("""
                UPDATE image_file SET retired_at=now() WHERE image_id=@id AND file_id<>@next AND retired_at IS NULL;
                UPDATE image_file SET retired_at=NULL WHERE image_id=@id AND file_id=@next AND content_sha256=@hash
                  AND retired_at IS NOT NULL RETURNING file_id
                """,db,tx);
            publish.Parameters.AddWithValue("id",a.Id);
            publish.Parameters.AddWithValue("next",candidate.Value);
            publish.Parameters.AddWithValue("hash",result.Output!.Sha256);
            if (await publish.ExecuteScalarAsync(ct) == null) throw new IOException("Candidate no longer available.");
        }
        await tx.CommitAsync(ct);
        return true;
    }
}
