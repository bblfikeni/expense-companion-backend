using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Companion.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddOutboxEventId : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "event_id",
                table: "outbox_messages",
                type: "uuid",
                nullable: true);

            migrationBuilder.Sql("""
                WITH contact_events AS (
                    SELECT id, (payload->>'eventId')::uuid AS event_id
                    FROM outbox_messages
                    WHERE type = 'ContactMessageSubmittedEvent'
                      AND payload->>'eventId' ~* '^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$'
                )
                UPDATE outbox_messages AS message
                SET event_id = contact.event_id
                FROM (
                    SELECT DISTINCT ON (event_id) id, event_id
                    FROM contact_events
                    ORDER BY event_id, id
                ) AS contact
                WHERE message.id = contact.id
                """);

            migrationBuilder.CreateIndex(
                name: "ix_outbox_messages_event_id",
                table: "outbox_messages",
                column: "event_id",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_outbox_messages_event_id",
                table: "outbox_messages");

            migrationBuilder.DropColumn(
                name: "event_id",
                table: "outbox_messages");
        }
    }
}
