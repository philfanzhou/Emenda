using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace ReviewWork;

public sealed record Ticket(Guid TaskId = default, Guid Lease = default, string? Category = null, string? Note = null,
    int Page = 0, string? Reference = null, int Revision = 0, string? Fragment = null, string? Decision = null,
    string? Reason = null, string? Body = null, Box[]? Regions = null, Guid? Question = null, Guid? Job = null,
    Guid? EditToken = null, Guid? EvidenceId = null, bool Adopt = false, string? Version = null);
public sealed record Box(Guid SourceId, double X0, double Y0, double X1, double Y1);

internal sealed class WorkConflict(string message) : Exception(message);

// Both native owners persist their own leases. No task identifier alone is a capability.
internal sealed class ReviewQueueStore(DbContext db, string owner, string student, string kind, int[] subjects,
    Guid actor, Guid grant, Guid id, Ticket input)
{
    internal sealed record Row(Guid Id, string Version, string State, Guid? Lease, Guid? Holder,
        bool Active, int Attempts, string Payload, string? Result);
    internal static readonly JsonSerializerOptions Options = JsonSerializerOptions.Web;
    internal static readonly string[] Categories = ["misjudged", "missing", "crop", "wrongCrop", "merged", "location",
        "answer", "cause", "grade", "other", "deeper", "history", "specific", "focus", "omission", "report"];
    internal static bool Suggestion(string category) => category is "deeper" or "history" or "specific" or "focus" or "omission" or "report";
    internal static bool Dispute(string category) => !Suggestion(category) && category is not ("crop" or "location" or "cause" or "grade");
    internal static bool Mutating(string op) => op is "feedback" or "claim" or "resolve" or "withdraw" or "renew";

    internal async Task<object> List(int offset, CancellationToken ct)
    {
        var rows = await db.Database.SqlQuery<string>($"""
            SELECT jsonb_build_object('id',source_id,'taskId',id,'kind',kind,'subject',subject,'state',state,
                'target',payload->>'category','page',payload->'page','attempts',attempts,
                'due',due,'createdAt',created_at,'available',due<=now() AND state<>'waiting_evidence')::text AS "Value"
            FROM review_task WHERE owner={owner} AND student_id={student} AND kind={kind}
                AND (kind <> 'mistake' OR payload->>'category' IS DISTINCT FROM 'initial')
                AND subject=ANY({subjects}) AND state IN ('pending','processing','retrying','waiting_evidence')
                AND NOT (state='waiting_evidence' AND payload->>'category'='mistakeAudit')
            ORDER BY created_at,id LIMIT 51 OFFSET {offset}
            """).ToListAsync(ct);
        return new { tasks = rows.Take(50).Select(v => JsonSerializer.Deserialize<JsonElement>(v)),
            next = rows.Count > 50 ? offset + 50 : (int?)null };
    }

    internal async Task<Row?> Lock(CancellationToken ct)
    {
        if (db.Database.CurrentTransaction == null) throw new InvalidOperationException("Missing task transaction.");
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({owner + student + kind + id}, 71))", ct);
        return (await db.Database.SqlQuery<Row>($"""
            SELECT id AS "Id",version AS "Version",state AS "State",lease AS "Lease",holder AS "Holder",
                due>now() AS "Active",attempts AS "Attempts",payload::text AS "Payload",result::text AS "Result"
            FROM review_task WHERE owner={owner} AND student_id={student} AND kind={kind} AND source_id={id}
                AND id={input.TaskId} AND subject=ANY({subjects})
                AND (kind <> 'mistake' OR payload->>'category' IS DISTINCT FROM 'initial') FOR UPDATE
            """).ToListAsync(ct)).SingleOrDefault();
    }

    private Guid Holder => new(System.Security.Cryptography.SHA256.HashData(
        System.Text.Encoding.UTF8.GetBytes($"{grant}/{actor}"))[..16]);

    internal void Require(Row? row, string version)
    {
        if (row == null || row.State != "processing" || !row.Active || row.Lease != input.Lease ||
            row.Holder != Holder || row.Version != version)
            throw new WorkConflict("The lease or source changed. Reclaim the current task.");
    }

    // A parent revision or recrop increments the source version. Permit the active
    // holder to read the new evidence, but require its current digest on acceptance.
    internal void RequireContext(Row? row, string version) =>
        Require(row, row != null && Target(row).Category == "mistakeAudit" ? row.Version : version);

    internal static Ticket Target(Row row) => JsonSerializer.Deserialize<Ticket>(row.Payload, Options)!;
    internal async Task<object> Execute(string operation, int subject, string version, CancellationToken ct,
        Func<Row,Task<object>>? apply = null, object? context = null, bool canStart = false)
    {
        if (!subjects.Contains(subject) || id == Guid.Empty) throw new WorkConflict("Invalid material scope.");
        await using var tx = db.Database.CurrentTransaction == null ? await db.Database.BeginTransactionAsync(ct) : null;
        var row = await Lock(ct);
        var key = input.TaskId;
        object reply;
        if (operation == "status")
        {
            var history = await db.Database.SqlQuery<string>($"""
                SELECT jsonb_build_object('taskId',t.id,'state',t.state,'category',f.category,
                    'page',t.payload->'page','result',t.result->>'decision','reason',t.result->>'reason',
                    'mine',f.actor={actor},'question',t.payload->'question','reference',t.payload->'reference')::text AS "Value"
                FROM review_task t JOIN data_feedback f ON f.task_id=t.id
                WHERE t.owner={owner} AND t.student_id={student} AND t.kind={kind} AND t.source_id={id}
                    AND t.subject={subject} ORDER BY f.created_at DESC LIMIT 30
                """).ToListAsync(ct);
            reply = new { feedback = history.Select(v => JsonSerializer.Deserialize<JsonElement>(v)) };
        }
        else if (operation == "feedback" || operation == "claim" && key == Guid.Empty)
        {
            var initial = operation == "claim";
            var category = initial ? "initial" : input.Category;
            if (initial ? !canStart : category == null || !Categories.Contains(category))
                throw new WorkConflict("Invalid feedback or automatic review scope.");
            if (input.Note?.Length > 1500 || input.Reference?.Length > 80 || input.Fragment?.Length > 1200 ||
                input.Page is < 0 or > 100 || input.Revision < 0 || input.Regions?.Length > 12 ||
                input.Version != null && input.Version != version)
                throw new WorkConflict("Invalid or stale feedback target.");
            var ticket = initial ? new Ticket(Category: category) : new Ticket(Category: category, Note: input.Note?.Trim(),
                Page: input.Page, Reference: input.Reference, Revision: input.Revision, Fragment: input.Fragment,
                Regions: input.Regions, Question: input.Question, Job: input.Job, EditToken: input.EditToken, EvidenceId: input.EvidenceId);
            var payload = JsonSerializer.Serialize(ticket, Options);
            var prior = await db.Database.SqlQuery<Guid>($"""
                SELECT t.id AS "Value" FROM review_task t WHERE owner={owner} AND student_id={student} AND kind={kind}
                    AND source_id={id} AND subject={subject}
                    AND (({initial} AND payload->>'category'='initial') OR (version={version} AND payload={payload}::jsonb))
                    AND state IN ('pending','retrying','processing','waiting_evidence')
                    AND ({initial} OR EXISTS(SELECT 1 FROM data_feedback f WHERE f.task_id=t.id AND actor={actor}))
                """).FirstOrDefaultAsync(ct);
            key = prior != Guid.Empty ? prior : Guid.NewGuid();
            if (prior == Guid.Empty)
            {
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO review_task(id,owner,student_id,subject,kind,source_id,version,state,due,attempts,payload,created_at)
                    VALUES({key},{owner},{student},{subject},{kind},{id},{version},'pending',now(),0,{payload}::jsonb,now())
                    """, ct);
                if (!initial)
                    await db.Database.ExecuteSqlInterpolatedAsync($"""
                        INSERT INTO data_feedback VALUES({Guid.NewGuid()},{key},{actor},{category},
                            {(Suggestion(category!) ? "improvement" : "correction")},{payload}::jsonb,{input.Note ?? ""},now())
                        """, ct);
            }
            reply = initial ? await Claim(key, version, ct) : new { taskId = key, duplicate = prior != Guid.Empty };
        }
        else if (row == null) throw new WorkConflict("Unknown task.");
        else if (operation == "withdraw")
        {
            if (await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE review_task SET state='withdrawn',lease=NULL WHERE id={key}
                    AND state IN ('pending','retrying','processing','waiting_evidence')
                    AND EXISTS(SELECT FROM data_feedback WHERE task_id={key} AND actor={actor})
                """, ct) != 1) throw new WorkConflict("Cannot withdraw this feedback.");
            reply = new { withdrawn = true };
        }
        else if (operation == "claim" && Target(row).Category == "initial" && !canStart)
        {
            if (row.State == "processing" && row.Active || row.State is not ("pending" or "processing" or "retrying"))
                throw new WorkConflict("Task is not available.");
            reply = new { state = "superseded" };
            await Finish(row, reply, ct, "superseded");
        }
        else if (operation == "claim" && Target(row).Category == "mistakeAudit" &&
            row is { State: "processing", Active: false, Attempts: >= 3 })
        {
            // A worker can die before resolving a failed attempt. Bound recovery
            // even when every lease expires without a response.
            reply = new { state = "waiting_evidence", outcome = "uncertain", reason = "Audit lease limit reached." };
            await Finish(row, reply, ct, "waiting_evidence");
        }
        else if (operation == "claim") reply = await Claim(key, version, ct);
        else if (operation == "resolve" && row.State == "completed" && row.Holder == Holder && row.Lease == input.Lease)
            reply = JsonSerializer.Deserialize<JsonElement>(row.Result!);
        else
        {
            var audit = Target(row).Category == "mistakeAudit";
            if (audit) RequireContext(row, version);
            else Require(row, version);
            if (operation == "feedback-context") reply = new { taskId = key, target = Target(row), version, context };
            else if (operation == "renew")
            {
                await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE review_task SET due=now()+interval '15 minutes' WHERE id={key}", ct);
                reply = new { renewed = true };
            }
            else if (operation == "resolve" && input.Reason is { Length: > 0 and <= 1000 } reason)
            {
                if (string.IsNullOrWhiteSpace(reason)) throw new WorkConflict("Provide a reason.");
                if (audit && input.Decision is not ("retry" or "confirmed" or "insufficient_evidence"))
                    throw new WorkConflict("Correct the parent before resolving an audit.");
                var state = input.Decision switch
                {
                    "retry" when row.Attempts < 3 => "retrying",
                    "retry" or "insufficient_evidence" => "waiting_evidence",
                    "confirmed" when Target(row).Category != "initial" => "completed",
                    "recrop" or "reject" or "publish" when apply != null => "completed",
                    _ => throw new WorkConflict("Use submit_review to save corrections.")
                };
                var result = input.Decision is "recrop" or "reject" or "publish" ? await apply!(row) : null;
                if (audit)
                {
                    if (input.Decision == "confirmed" && (input.Fragment != version ||
                        input.Revision < Target(row).Revision || string.IsNullOrWhiteSpace(input.Body) || input.Body.Length > 256))
                        throw new WorkConflict("Verify the latest audit source and identify the model.");
                    var outcome = state == "completed" ? input.Revision == Target(row).Revision ? "passed" : "corrected"
                        : state == "retrying" ? "retrying" : "uncertain";
                    reply = new { decision = input.Decision, reason, state, outcome, model = input.Body,
                        revision = input.Revision, version, verified = state == "completed" };
                }
                else reply = new { decision = input.Decision, reason, result, state };
                await Finish(row, reply, ct, state);
            }
            else throw new WorkConflict("Invalid task operation.");
        }
        if (tx != null) await tx.CommitAsync(ct);
        return reply;
    }

    private async Task<object> Claim(Guid taskId, string version, CancellationToken ct)
    {
        var lease = Guid.NewGuid();
        if (await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE review_task SET state='processing',holder={Holder},lease={lease},version={version},attempts=attempts+1,
                due=now()+interval '15 minutes'
            WHERE id={taskId} AND state IN ('pending','processing','retrying') AND due<=now()
                AND NOT EXISTS(SELECT FROM review_task WHERE owner={owner} AND student_id={student} AND kind={kind}
                    AND source_id={id} AND state='processing' AND due>now())
            """, ct) != 1) throw new WorkConflict("Task is not available.");
        return new { taskId, lease, version, expiresIn = 900 };
    }

    internal async Task Finish(Row row, object result, CancellationToken ct, string state = "completed")
    {
        var json = JsonSerializer.Serialize(result, Options);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE review_task SET state={state}, result={json}::jsonb, due=now()+interval '2 minutes' WHERE id={row.Id}
            """, ct);
    }
}
