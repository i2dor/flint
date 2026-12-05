using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BTCPayServer.Plugins.Flint.Migrations
{
    /// <inheritdoc />
    public partial class StablecoinAlerts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "AlertSentAt",
                schema: "BTCPayServer.Plugins.Flint",
                table: "StablecoinQuotes",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "AlertTierSent",
                schema: "BTCPayServer.Plugins.Flint",
                table: "StablecoinQuotes",
                type: "integer",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "StablecoinUnattributedAlerts",
                schema: "BTCPayServer.Plugins.Flint",
                columns: table => new
                {
                    SdkPaymentId = table.Column<string>(type: "text", nullable: false),
                    AlertSentAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    AlertTierSent = table.Column<int>(type: "integer", nullable: false),
                    StoreId = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StablecoinUnattributedAlerts", x => x.SdkPaymentId);
                });

            migrationBuilder.CreateIndex(
                name: "IX_StablecoinUnattributedAlerts_StoreId_AlertSentAt",
                schema: "BTCPayServer.Plugins.Flint",
                table: "StablecoinUnattributedAlerts",
                columns: new[] { "StoreId", "AlertSentAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "StablecoinUnattributedAlerts",
                schema: "BTCPayServer.Plugins.Flint");

            migrationBuilder.DropColumn(
                name: "AlertSentAt",
                schema: "BTCPayServer.Plugins.Flint",
                table: "StablecoinQuotes");

            migrationBuilder.DropColumn(
                name: "AlertTierSent",
                schema: "BTCPayServer.Plugins.Flint",
                table: "StablecoinQuotes");
        }
    }
}
