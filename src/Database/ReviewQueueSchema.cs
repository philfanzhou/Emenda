namespace Emenda.Database;

public static class ReviewQueueSchema
{
    public const string Sql = """
        CREATE TABLE IF NOT EXISTS review_task (
            id uuid NOT NULL PRIMARY KEY,
            owner text NOT NULL,
            student_id text NOT NULL,
            subject integer NOT NULL,
            kind text NOT NULL,
            source_id uuid NOT NULL,
            version text NOT NULL,
            state text NOT NULL,
            lease uuid,
            holder uuid,
            due timestamp with time zone NOT NULL,
            attempts integer NOT NULL,
            payload jsonb NOT NULL,
            result jsonb,
            created_at timestamp with time zone NOT NULL);
        CREATE INDEX IF NOT EXISTS review_task_queue_idx ON review_task(owner,student_id,kind,state,due);
        CREATE INDEX IF NOT EXISTS review_task_source_idx ON review_task(owner,student_id,kind,source_id);
        CREATE TABLE IF NOT EXISTS data_feedback (
            id uuid NOT NULL PRIMARY KEY,
            task_id uuid NOT NULL,
            actor uuid NOT NULL,
            category text NOT NULL,
            intent text NOT NULL,
            target jsonb NOT NULL,
            note text NOT NULL,
            created_at timestamp with time zone NOT NULL);
        CREATE INDEX IF NOT EXISTS data_feedback_task_idx ON data_feedback(task_id);
        """;
    internal static readonly string[] Columns =
    [
        "review_task|id|uuid|N",
        "review_task|owner|text|N",
        "review_task|student_id|text|N",
        "review_task|subject|integer|N",
        "review_task|kind|text|N",
        "review_task|source_id|uuid|N",
        "review_task|version|text|N",
        "review_task|state|text|N",
        "review_task|lease|uuid|Y",
        "review_task|holder|uuid|Y",
        "review_task|due|timestamp with time zone|N",
        "review_task|attempts|integer|N",
        "review_task|payload|jsonb|N",
        "review_task|result|jsonb|Y",
        "review_task|created_at|timestamp with time zone|N",
        "data_feedback|id|uuid|N",
        "data_feedback|task_id|uuid|N",
        "data_feedback|actor|uuid|N",
        "data_feedback|category|text|N",
        "data_feedback|intent|text|N",
        "data_feedback|target|jsonb|N",
        "data_feedback|note|text|N",
        "data_feedback|created_at|timestamp with time zone|N",
    ];
    internal static readonly string[] Indexes =
    [
        "review_task_pkey|review_task|id|U",
        "review_task_queue_idx|review_task|owner,student_id,kind,state,due|N",
        "review_task_source_idx|review_task|owner,student_id,kind,source_id|N",
        "data_feedback_pkey|data_feedback|id|U",
        "data_feedback_task_idx|data_feedback|task_id|N",
    ];
    internal static readonly string[] Constraints =
    [
        "review_task_pkey|p|id|-|-|-|V",
        "data_feedback_pkey|p|id|-|-|-|V",
    ];
}
