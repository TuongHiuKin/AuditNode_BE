using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AuditNode.Infrastructure.Migrations
{
    /// <summary>
    /// Separates administrative disablement from brute-force lockout.
    ///
    /// Accounts disabled before this migration were encoded as a lockout_end set a century ahead.
    /// Those rows are converted to is_disabled = true and their lockout_end cleared, so the same
    /// account means the same thing before and after: it cannot sign in, an administrator can
    /// re-enable it, and it is not reported as "locked out after failed attempts".
    ///
    /// The 50-year threshold is what tells the two cases apart. A genuine lockout is minutes long;
    /// nothing but the old disable path ever wrote a lockout_end beyond a decade.
    /// </summary>
    public partial class AddIsDisabledToAppUsers : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "is_disabled",
                table: "app_users",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            // Backfill before any code reads the new column.
            migrationBuilder.Sql("""
                UPDATE app_users
                   SET is_disabled = TRUE,
                       lockout_end = NULL
                 WHERE lockout_end IS NOT NULL
                   AND lockout_end > (NOW() + INTERVAL '50 years');
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Restore the old encoding, or every disabled account silently becomes enabled on
            // rollback.
            migrationBuilder.Sql("""
                UPDATE app_users
                   SET lockout_end = (NOW() + INTERVAL '100 years')
                 WHERE is_disabled = TRUE;
                """);

            migrationBuilder.DropColumn(
                name: "is_disabled",
                table: "app_users");
        }
    }
}
