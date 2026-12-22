using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Everywhere.Database.Migrations.V2;

/// <inheritdoc />
public partial class AddLastUserMessageAt : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<long>(
            name: "LastUserMessageAt",
            table: "Chats",
            type: "INTEGER",
            nullable: false,
            defaultValue: 0L);

        // Backfill from stored user-originated node timestamps (User = 2, UserStrategy = 5, UserAction = 6),
        // falling back to the conversation creation time when no user node exists.
        migrationBuilder.Sql(
            """
            UPDATE "Chats"
            SET "LastUserMessageAt" = COALESCE(
                (SELECT MAX("Nodes"."CreatedAt")
                 FROM "Nodes"
                 WHERE "Nodes"."ChatContextId" = "Chats"."Id"
                   AND "Nodes"."MessageKind" IN (2, 5, 6)),
                "Chats"."CreatedAt"
            );
            """);

        migrationBuilder.DropIndex(
            name: "IX_Chats_ActiveHistory",
            table: "Chats");

        migrationBuilder.DropIndex(
            name: "IX_Chats_ArchivedHistory",
            table: "Chats");

        migrationBuilder.DropIndex(
            name: "IX_Chats_TemporaryHistory",
            table: "Chats");

        migrationBuilder.CreateIndex(
            name: "IX_Chats_ActiveHistory",
            table: "Chats",
            columns: new[] { "IsPinned", "LastUserMessageAt", "Id" },
            descending: Array.Empty<bool>(),
            filter: "\"ArchivedAt\" IS NULL");

        migrationBuilder.CreateIndex(
            name: "IX_Chats_ArchivedHistory",
            table: "Chats",
            columns: new[] { "IsPinned", "LastUserMessageAt", "Id" },
            descending: Array.Empty<bool>(),
            filter: "\"ArchivedAt\" IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_Chats_TemporaryHistory",
            table: "Chats",
            columns: new[] { "IsPinned", "LastUserMessageAt", "Id" },
            descending: Array.Empty<bool>(),
            filter: "\"IsTemporary\" = 1 AND \"ArchivedAt\" IS NULL");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_Chats_ActiveHistory",
            table: "Chats");

        migrationBuilder.DropIndex(
            name: "IX_Chats_ArchivedHistory",
            table: "Chats");

        migrationBuilder.DropIndex(
            name: "IX_Chats_TemporaryHistory",
            table: "Chats");

        migrationBuilder.DropColumn(
            name: "LastUserMessageAt",
            table: "Chats");

        migrationBuilder.CreateIndex(
            name: "IX_Chats_ActiveHistory",
            table: "Chats",
            columns: new[] { "IsPinned", "UpdatedAt", "Id" },
            descending: Array.Empty<bool>(),
            filter: "\"ArchivedAt\" IS NULL");

        migrationBuilder.CreateIndex(
            name: "IX_Chats_ArchivedHistory",
            table: "Chats",
            columns: new[] { "IsPinned", "UpdatedAt", "Id" },
            descending: Array.Empty<bool>(),
            filter: "\"ArchivedAt\" IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_Chats_TemporaryHistory",
            table: "Chats",
            columns: new[] { "IsPinned", "UpdatedAt", "Id" },
            descending: Array.Empty<bool>(),
            filter: "\"IsTemporary\" = 1 AND \"ArchivedAt\" IS NULL");
    }
}
