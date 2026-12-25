using FuelPro.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FuelPro.Data.Migrations
{
    [DbContext(typeof(FuelProDbContext))]
    [Migration("20261220120000_AddOilDefSaleToDsmEntry")]
    public partial class AddOilDefSaleToDsmEntry : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "OilSale",
                table: "DsmEntries",
                type: "TEXT",
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<decimal>(
                name: "DefSale",
                table: "DsmEntries",
                type: "TEXT",
                nullable: false,
                defaultValue: 0m);
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "OilSale",
                table: "DsmEntries");

            migrationBuilder.DropColumn(
                name: "DefSale",
                table: "DsmEntries");
        }
    }
}
