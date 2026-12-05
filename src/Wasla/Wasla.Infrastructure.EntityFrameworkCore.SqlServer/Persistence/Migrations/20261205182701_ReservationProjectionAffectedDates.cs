using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Wasla.Infrastructure.EntityFrameworkCore.SqlServer.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ReservationProjectionAffectedDates : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateOnly>(
                name: "BusinessDate",
                table: "ReservationProjectionInvalidations",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "FullPracticeRefresh",
                table: "ReservationProjectionInvalidations",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateOnly>(
                name: "PreviousBusinessDate",
                table: "ReservationProjectionInvalidations",
                type: "date",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "BusinessDate",
                table: "ReservationProjectionInvalidations");

            migrationBuilder.DropColumn(
                name: "FullPracticeRefresh",
                table: "ReservationProjectionInvalidations");

            migrationBuilder.DropColumn(
                name: "PreviousBusinessDate",
                table: "ReservationProjectionInvalidations");
        }
    }
}
