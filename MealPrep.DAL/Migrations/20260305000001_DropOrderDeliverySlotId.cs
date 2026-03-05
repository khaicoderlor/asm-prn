using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MealPrep.DAL.Migrations
{
    /// <inheritdoc />
    public partial class DropOrderDeliverySlotId : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Orders.DeliverySlotId tồn tại trong DB từ schema cũ nhưng không còn
            // trong EF model (đã chuyển DeliverySlotId xuống OrderItem).
            // Migration này đồng bộ DB với model hiện tại.
            migrationBuilder.DropColumn(
                name: "DeliverySlotId",
                table: "Orders");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "DeliverySlotId",
                table: "Orders",
                type: "integer",
                nullable: true);
        }
    }
}
