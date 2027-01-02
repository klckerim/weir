using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Weir.Gateway.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddRequestLogStreamed : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "streamed",
                table: "request_log",
                type: "boolean",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "streamed",
                table: "request_log");
        }
    }
}
