using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pothole.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddPotholeMerge : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "MergedIntoId",
                table: "potholes",
                type: "uuid",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "MergedIntoId",
                table: "potholes");
        }
    }
}
