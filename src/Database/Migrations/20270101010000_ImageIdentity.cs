using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Emenda.Database;

[DbContext(typeof(MistakeDbContext)), Migration(MigrationId)]
public sealed class ImageIdentity : Migration
{
    internal const string MigrationId = "20270101010000_ImageIdentity";
    internal static readonly string[] Columns =
    [
        "image|handle|text|N", "image|image_id|uuid|N", "image|current_file_id|uuid|N", "image|revision|bigint|N",
        "image_file|file_id|uuid|N", "image_file|image_id|uuid|N", "image_file|variant|text|N",
        "image_file|object_key|text|N", "image_file|source_file_id|uuid|Y",
        "image_file|content_sha256|text|Y", "image_file|mime_type|text|Y", "image_file|byte_length|bigint|Y"
    ];

    internal static readonly string[] Indexes =
    [
        "image_pkey|image|image_id|U", "image_file_pkey|image_file|file_id|U",
        "image_handle|image|handle|U", "image_key|image_file|object_key|N", "image_variant|image_file|source_file_id,variant|U",
        "image_file_owner|image_file|image_id,file_id|U"
    ];

    internal static readonly string[] Constraints =
    [
        "image_pkey|p|image_id|-|-|-|V", "image_file_pkey|p|file_id|-|-|-|V",
        "image_file_owner|u|image_id,file_id|-|-|-|V",
        "current_image_file|f|image_id,current_file_id|image_file|image_id,file_id|a|V",
        "image_file_image|f|image_id|image|image_id|c|V",
        "image_variant_source|f|image_id,source_file_id|image_file|image_id,file_id|c|V",
        "image_revision|c|revision|-|-|-|V","image_variant_kind|c|variant,source_file_id|-|-|-|V"
    ];

    // Many historical receipts can resolve to the same published target. Preserve each existing receipt when aliases have different ownership.
    protected override void Up(MigrationBuilder builder) => builder.Sql("""
        CREATE TABLE image (
            image_id uuid PRIMARY KEY, handle text NOT NULL, current_file_id uuid NOT NULL,
            revision bigint NOT NULL DEFAULT 1 CONSTRAINT image_revision CHECK(revision>0));
        CREATE TABLE image_file (
            file_id uuid PRIMARY KEY, image_id uuid NOT NULL, object_key text NOT NULL,
            content_sha256 text, mime_type text, byte_length bigint,
            variant text NOT NULL DEFAULT 'full', source_file_id uuid,
            CONSTRAINT image_variant_kind CHECK ((variant='full' AND source_file_id IS NULL) OR
                (variant IN ('medium','small','thumbnail') AND source_file_id IS NOT NULL)),
            CONSTRAINT image_file_image FOREIGN KEY (image_id) REFERENCES image(image_id) ON DELETE CASCADE,
            CONSTRAINT image_file_owner UNIQUE(image_id,file_id),
            CONSTRAINT image_variant_source FOREIGN KEY(image_id,source_file_id)
                REFERENCES image_file(image_id,file_id) ON DELETE CASCADE);
        CREATE UNIQUE INDEX image_handle ON image(handle);
        CREATE INDEX image_key ON image_file(object_key);
        CREATE UNIQUE INDEX image_variant ON image_file(source_file_id,variant);
        ALTER TABLE image ADD CONSTRAINT current_image_file FOREIGN KEY(image_id,current_file_id)
            REFERENCES image_file(image_id,file_id) DEFERRABLE INITIALLY DEFERRED;

        CREATE TEMP TABLE image_seed ON COMMIT DROP AS
          SELECT gen_random_uuid() image_id,gen_random_uuid() file_id,handle,target,
                 max(digest) FILTER(WHERE length(digest)=64) digest
          FROM image_location WHERE ready GROUP BY handle,target;
        INSERT INTO image(image_id,handle,current_file_id) SELECT image_id,handle,file_id FROM image_seed;
        INSERT INTO image_file(file_id,image_id,object_key,content_sha256)
          SELECT file_id,image_id,target,digest FROM image_seed;
        """ + ImageReferences.Install);

    protected override void Down(MigrationBuilder builder) => builder.Sql(ImageReferences.Uninstall + """
        ALTER TABLE image DROP CONSTRAINT current_image_file;
        DROP TABLE image_file;
        DROP TABLE image;
        """);
}
