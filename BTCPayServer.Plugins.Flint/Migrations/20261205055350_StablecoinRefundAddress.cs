using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BTCPayServer.Plugins.Flint.Migrations
{
    /// <inheritdoc />
    public partial class StablecoinRefundAddress : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "RefundAddress",
                schema: "BTCPayServer.Plugins.Flint",
                table: "StablecoinQuotes",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "LastAlertedStatus",
                schema: "BTCPayServer.Plugins.Flint",
                table: "StablecoinQuotes",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RefundTxHash",
                schema: "BTCPayServer.Plugins.Flint",
                table: "StablecoinQuotes",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "LastSentStatus",
                schema: "BTCPayServer.Plugins.Flint",
                table: "StablecoinQuotes",
                type: "text",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "RefundAddress",
                schema: "BTCPayServer.Plugins.Flint",
                table: "StablecoinQuotes");

            migrationBuilder.DropColumn(
                name: "LastAlertedStatus",
                schema: "BTCPayServer.Plugins.Flint",
                table: "StablecoinQuotes");

            migrationBuilder.DropColumn(
                name: "RefundTxHash",
                schema: "BTCPayServer.Plugins.Flint",
                table: "StablecoinQuotes");

            migrationBuilder.DropColumn(
                name: "LastSentStatus",
                schema: "BTCPayServer.Plugins.Flint",
                table: "StablecoinQuotes");
        }
    }
}
