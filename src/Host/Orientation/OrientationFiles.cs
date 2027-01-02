using System.Security.Cryptography;
using Emenda.Common.Oss;
using Emenda.Database;
using Emenda.Host.Services.Images;
using Emenda.Service.Intake;
using Microsoft.EntityFrameworkCore;
using Minio;
using Minio.DataModel.Args;

namespace ImageProcessing;

public sealed class OrientationFiles(MistakeDbContext db, IImageObjectStore objects, OssOptions options, IConfiguration config)
{
    private const string Prefix = "emenda/orientation/";
    internal async Task<string> SignAsync(ImageAttempt a, int seconds, CancellationToken ct)
    {
        if (!a.Key.StartsWith(Prefix, StringComparison.Ordinal)) throw new IOException();
        var origin = new Uri(config["Orientation:S3Origin"] ?? options.InternalEndpoint);
        using var signer = new MinioClient().WithEndpoint(origin.Authority)
            .WithCredentials(options.AccessKey,options.SecretKey).WithSSL(origin.Scheme == "https").WithRegion("us-east-1").Build();
        return await signer.PresignedGetObjectAsync(new PresignedGetObjectArgs()
            .WithBucket(options.BucketName).WithObject(a.Key).WithExpiry(seconds)).WaitAsync(ct);
    }

    private async Task<byte[]> ReadAsync(string key, string hash, int length, CancellationToken ct)
    {
        if (!key.StartsWith(Prefix, StringComparison.Ordinal) || length is <=0 or > 31457280) throw new IOException();
        await using var stream = await objects.OpenReadAsync(key,ct) ?? throw new IOException();
        var data = new byte[length];
        await stream.ReadExactlyAsync(data,ct);
        if (await stream.ReadAsync(new byte[1],ct)!=0 || Convert.ToHexStringLower(SHA256.HashData(data)) != hash)
            throw new IOException("Image digest mismatch.");
        return data;
    }

    internal async Task<Guid> StageAsync(ImageAttempt a, OutputInfo output, byte[] bytes, CancellationToken ct)
    {
        var file = Guid.NewGuid();
        var key = Prefix + file.ToString("N");
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO image_file(file_id,image_id,object_key,content_sha256,mime_type,byte_length,retired_at)
            VALUES({file},{a.Id},{key},{output.Sha256},{output.MediaType},{bytes.LongLength},now())
            """,ct);
        if (await LayoutObjectStore.PutAsync(objects,key,bytes,output.MediaType).WaitAsync(ct) != key) throw new IOException();
        await ReadAsync(key,output.Sha256,bytes.Length,ct);
        return file;
    }

    private sealed record State(string Status, string Key, string Digest, string Mime, long Length, int Degrees);
    // Existing receipts bind the immutable page digest. Only admit normalized bytes to that store.
    internal async Task<ExtractionImage> PrepareAsync(string scope, ExtractionImage input, CancellationToken ct, Action<int>? recordTurn = null)
    {
        var (identity,digest) = await EnqueueAsync(scope,input,ct);
        var handle = Prefix + identity.ToString("N");
        var bytes = input.Content;
        return await WaitAsync(handle,digest,bytes,ct,recordTurn);
    }

    internal async Task<(Guid Id,string Digest)> EnqueueAsync(string scope, ExtractionImage input, CancellationToken ct)
    {
        var bytes = input.Content;
        var mime = input.ContentType;
        if (bytes.Length is 0 or > 31457280 || !InputFormats.Matches(bytes,mime))
            throw new ExtractionException("invalid_image");
        var digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var identity = Emenda.Host.Services.Extraction.Payload.Identity($"orientation:{scope}:{digest}");
        var handle = Prefix + identity.ToString("N");
        var fid = Guid.NewGuid();
        var key = Prefix + fid.ToString("N");
        bool admitted;
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            // Concurrent replays can conflict on either the primary key or the unique handle.
            // Verify both identifiers against the committed winner before resuming a write.
            admitted = await db.Database.ExecuteSqlAsync($"""
                INSERT INTO image(image_id,handle,current_file_id,orientation_started,orientation_status,orientation_operation)
                VALUES({identity},{handle},{fid},now(),'writing',gen_random_uuid()) ON CONFLICT DO NOTHING
                """,ct) == 1;
            if (admitted)
                await db.Database.ExecuteSqlAsync($"""
                    INSERT INTO image_file(image_id,file_id,object_key,content_sha256,mime_type,byte_length)
                    VALUES({identity},{fid},{key},{digest},{mime},{bytes.LongLength})
                    """,ct);
            await tx.CommitAsync(ct);
        }
        if (!admitted)
        {
            var writing = await db.Database.SqlQuery<string?>($"""
                SELECT CASE WHEN orientation_status='writing' THEN object_key END AS "Value"
                FROM image JOIN image_file ON current_file_id=file_id
                WHERE image.image_id={identity} AND handle={handle} AND image_file.image_id=image.image_id
                """).SingleAsync(ct);
            if (writing != null) { key = writing; admitted = true; }
        }
        if (admitted)
        {
            if (await LayoutObjectStore.PutAsync(objects,key,bytes,mime).WaitAsync(ct) != key) throw new IOException();
            await db.Database.ExecuteSqlAsync($"""
                UPDATE image SET orientation_status='pending',next_retry_at=now()
                WHERE image_id={identity} AND orientation_status='writing'
                """,ct);
        }
        return (identity,digest);
    }

    internal async Task<ExtractionImage> CurrentAsync(Guid id, bool preview, CancellationToken ct)
    {
        var file = await db.Database.SqlQuery<State>($"""
            SELECT orientation_status AS "Status",object_key AS "Key",content_sha256 AS "Digest",
                mime_type AS "Mime",byte_length AS "Length",0 AS "Degrees"
            FROM image JOIN image_file ON current_file_id=file_id WHERE image.image_id={id}
            """).SingleAsync(ct);
        if (!preview && file.Status != "complete") throw new ExtractionException("orientation_pending",503);
        return new() { ContentType=file.Mime, Content=await ReadAsync(file.Key,file.Digest,checked((int)file.Length),ct) };
    }

    private async Task<ExtractionImage> WaitAsync(string handle,string digest,byte[] bytes,CancellationToken ct,Action<int>? recordTurn)
    {
        for (int i = 0; i < 160; i++)
        {
            var state = await db.Database.SqlQuery<State>($"""
                SELECT orientation_status AS "Status",object_key AS "Key",content_sha256 AS "Digest",
                    mime_type AS "Mime",byte_length AS "Length",coalesce((orientation_result->>'degrees')::integer,0) AS "Degrees"
                FROM image JOIN image_file ON current_file_id=file_id WHERE handle={handle}
                """).SingleAsync(ct);
            if (state.Status == "failed") throw new ExtractionException("invalid_image",422);
            if (state.Status == "complete")
            {
                recordTurn?.Invoke(state.Degrees);
                return new ExtractionImage { ContentType=state.Mime,Content=state.Digest==digest ? bytes :
                    await ReadAsync(state.Key,state.Digest,checked((int)state.Length),ct) };
            }
            if (state.Status == "retry") break;
            await Task.Delay(250,ct);
        }
        throw new ExtractionException("orientation_pending",503);
    }

    internal async Task CollectAsync(CancellationToken ct)
    {
        // A failed receipt can outlive the transfer or the repair of one of its owners.
        // Retain it until the last archive reference is gone.
        await db.Database.ExecuteSqlRawAsync("""
            DELETE FROM worksheet_page w USING (
                SELECT p.student_id,p.id FROM worksheet_page p JOIN image i ON i.image_id=p.pending_image
                WHERE i.orientation_status='failed' AND i.orientation_started<now()-interval '1 hour'
                  AND NOT EXISTS (SELECT FROM archive_page_use u WHERE u.student_id=p.student_id AND u.page_id=p.id)
                  AND NOT EXISTS (SELECT FROM student_worksheet a WHERE a.student_id=p.student_id AND p.id=ANY(a.pages))
                  AND NOT EXISTS (SELECT FROM student_exam a WHERE a.student_id=p.student_id AND p.id=ANY(a.pages))
                LIMIT 100 FOR UPDATE OF p SKIP LOCKED
            ) orphan WHERE w.student_id=orphan.student_id AND w.id=orphan.id
            """, ct);
        var rows = await db.Database.SqlQuery<Guid>($"""
            UPDATE image SET orientation_status='discarded' WHERE image_id IN (
                SELECT image_id FROM image WHERE starts_with(handle,{Prefix}) AND
                NOT EXISTS(SELECT FROM worksheet_page WHERE pending_image=image.image_id) AND
                orientation_status IN ('complete','failed','writing','discarded') AND
                orientation_started < now()-interval '1 hour' LIMIT 100 FOR UPDATE SKIP LOCKED)
            RETURNING image_id AS "Value"
            """).ToListAsync(ct);
        foreach (var id in rows)
        {
            var keys = await db.Database.SqlQuery<string>($"""
                SELECT object_key AS "Value" FROM image_file WHERE image_id={id}
                """).ToListAsync(ct);
            foreach (var key in keys)
            {
                if (!key.StartsWith(Prefix,StringComparison.Ordinal)) throw new IOException();
                if (!await objects.DeleteAsync(key,ct) && await objects.ObjectExistsOrThrowAsync(key,ct)) throw new IOException();
            }
            await db.Database.ExecuteSqlAsync($"DELETE FROM image WHERE image_id={id} AND orientation_status='discarded'",ct);
        }
    }
}
