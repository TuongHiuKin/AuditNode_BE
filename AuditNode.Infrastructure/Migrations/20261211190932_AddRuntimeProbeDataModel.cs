using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AuditNode.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddRuntimeProbeDataModel : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "probe_enabled",
                table: "port_mappings",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "probe_http_path",
                table: "port_mappings",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "probe_kind",
                table: "port_mappings",
                type: "character varying(8)",
                maxLength: 8,
                nullable: false,
                defaultValue: "TCP");

            migrationBuilder.CreateTable(
                name: "probe_results",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    port_mapping_id = table.Column<Guid>(type: "uuid", nullable: false),
                    status = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: false),
                    latency_ms = table.Column<int>(type: "integer", nullable: true),
                    checked_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    changed_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_probe_results", x => x.id);
                    table.CheckConstraint("ck_probe_results_status", "status IN ('UNKNOWN', 'UP', 'DOWN')");
                    table.ForeignKey(
                        name: "FK_probe_results_port_mappings_port_mapping_id",
                        column: x => x.port_mapping_id,
                        principalTable: "port_mappings",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "probe_status_changes",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    port_mapping_id = table.Column<Guid>(type: "uuid", nullable: false),
                    old_status = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: false),
                    new_status = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: false),
                    at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_probe_status_changes", x => x.id);
                    table.CheckConstraint("ck_probe_status_changes_new_status", "new_status IN ('UNKNOWN', 'UP', 'DOWN')");
                    table.CheckConstraint("ck_probe_status_changes_old_status", "old_status IN ('UNKNOWN', 'UP', 'DOWN')");
                    table.ForeignKey(
                        name: "FK_probe_status_changes_port_mappings_port_mapping_id",
                        column: x => x.port_mapping_id,
                        principalTable: "port_mappings",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.AddCheckConstraint(
                name: "ck_port_mappings_probe_http_path",
                table: "port_mappings",
                sql: "probe_http_path IS NULL OR left(probe_http_path, 1) = '/'");

            migrationBuilder.AddCheckConstraint(
                name: "ck_port_mappings_probe_kind",
                table: "port_mappings",
                sql: "probe_kind IN ('TCP', 'HTTP')");

            migrationBuilder.CreateIndex(
                name: "IX_probe_results_port_mapping_id",
                table: "probe_results",
                column: "port_mapping_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_probe_status_changes_port_mapping_id_at",
                table: "probe_status_changes",
                columns: new[] { "port_mapping_id", "at" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "probe_results");

            migrationBuilder.DropTable(
                name: "probe_status_changes");

            migrationBuilder.DropCheckConstraint(
                name: "ck_port_mappings_probe_http_path",
                table: "port_mappings");

            migrationBuilder.DropCheckConstraint(
                name: "ck_port_mappings_probe_kind",
                table: "port_mappings");

            migrationBuilder.DropColumn(
                name: "probe_enabled",
                table: "port_mappings");

            migrationBuilder.DropColumn(
                name: "probe_http_path",
                table: "port_mappings");

            migrationBuilder.DropColumn(
                name: "probe_kind",
                table: "port_mappings");
        }
    }
}
