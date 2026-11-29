namespace Emenda.Database;

/// <summary>
/// Schema v31: retires AI Tutor conversation collection (schema v18). Drops <c>conversation_collection_job</c>,
/// <c>conversation_mistake_receipt</c> and <c>mistake_item.conversation_active</c>, deletes every conversation-backed
/// mistake with its process logs, and narrows <c>source_kind</c> to <c>extraction</c> and <c>legacy</c>. Every removed
/// row is first copied unchanged into <c>legacy_archive</c> (<c>kind</c> <c>row</c>), so nothing is lost. Display
/// variant tasks for conversation images are dropped too: those images are no longer referenced by any row, and the
/// objects under <c>mistakes/conversation/</c> are left for the operator to remove from storage.
/// </summary>
public static class ConversationRemovalSchema
{
    public const string Migration = "20261203000000_RetireConversationCollection";

    public const string JobReason = "conversation_collection_retired";
    public const string ReceiptReason = "conversation_receipt_retired";
    public const string ItemReason = "conversation_mistake_retired";
    public const string LogReason = "conversation_mistake_log_retired";

    public const string Up = $"""
        LOCK TABLE mistake_item, process_log, conversation_collection_job, conversation_mistake_receipt, image_variant_task
            IN ACCESS EXCLUSIVE MODE;
        INSERT INTO legacy_archive (source_table, source_key, kind, payload, reason, archived_at)
        SELECT 'conversation_collection_job', j.id::text, 'row', to_jsonb(j), '{JobReason}', now()
        FROM conversation_collection_job j ORDER BY j.id;
        INSERT INTO legacy_archive (source_table, source_key, kind, payload, reason, archived_at)
        SELECT 'conversation_mistake_receipt', r.event_id, 'row', to_jsonb(r), '{ReceiptReason}', now()
        FROM conversation_mistake_receipt r ORDER BY r.event_id;
        INSERT INTO legacy_archive (source_table, source_key, kind, payload, reason, archived_at)
        SELECT 'mistake_item', m.id::text, 'row', to_jsonb(m), '{ItemReason}', now()
        FROM mistake_item m WHERE m.source_kind = 'conversation' ORDER BY m.id;
        INSERT INTO legacy_archive (source_table, source_key, kind, payload, reason, archived_at)
        SELECT 'process_log', l.id::text, 'row', to_jsonb(l), '{LogReason}', now()
        FROM process_log l JOIN mistake_item m ON m.id = l.mistake_item_id
        WHERE m.source_kind = 'conversation' ORDER BY l.id;
        DELETE FROM image_variant_task WHERE path LIKE 'mistakes/conversation/%';
        -- process_log rows follow their item through the cascading foreign key.
        DELETE FROM mistake_item WHERE source_kind = 'conversation';
        DROP TABLE conversation_mistake_receipt;
        DROP TABLE conversation_collection_job;
        ALTER TABLE mistake_item DROP CONSTRAINT "CK_mistake_item_source_kind", DROP COLUMN conversation_active,
            ADD CONSTRAINT "CK_mistake_item_source_kind" CHECK (source_kind IN ('extraction','legacy'));
        """;

    // Forward-only like v20 and v22-v30: EF runs each migration in its own transaction, so refusing first keeps a
    // downgrade attempt from changing anything.
    public const string Down = "DO $$ BEGIN RAISE EXCEPTION 'conversation_collection_retirement_irreversible'; END $$;";

    /// <summary>Whether schema <paramref name="version"/> has the conversation collection tables and column.</summary>
    internal static bool Present(int version) => version is >= 18 and < 31;
}
