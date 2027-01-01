using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BloodLink.Requests.Api.Infrastructure.Persistence.Migrations;

/// <inheritdoc />
public partial class _20270101123444_AddFulfillmentSaga : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "BloodRequestSagas",
            schema: "requests",
            columns: table => new
            {
                CorrelationId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                CurrentState = table.Column<string>(
                    type: "nvarchar(64)",
                    maxLength: 64,
                    nullable: false
                ),
                NeededBy = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                FailureReason = table.Column<string>(
                    type: "nvarchar(512)",
                    maxLength: 512,
                    nullable: true
                ),
                AttemptCount = table.Column<int>(type: "int", nullable: false),
                ExcludedUnitIdsJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                PendingUnitIdsJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                AssignedUnitIdsJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                PendingMatchSucceeded = table.Column<bool>(type: "bit", nullable: false),
                PendingMatchFailureReason = table.Column<string>(
                    type: "nvarchar(512)",
                    maxLength: 512,
                    nullable: true
                ),
                ChosenBankId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                BankLatitude = table.Column<double>(type: "float", nullable: true),
                BankLongitude = table.Column<double>(type: "float", nullable: true),
                CourierId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                UnitsReservedWithInventory = table.Column<bool>(type: "bit", nullable: false),
                DeadlineScheduleTokenId = table.Column<Guid>(
                    type: "uniqueidentifier",
                    nullable: true
                ),
                CourierTimeoutScheduleTokenId = table.Column<Guid>(
                    type: "uniqueidentifier",
                    nullable: true
                ),
                DeliveryTimeoutScheduleTokenId = table.Column<Guid>(
                    type: "uniqueidentifier",
                    nullable: true
                ),
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_BloodRequestSagas", x => x.CorrelationId);
            }
        );
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "BloodRequestSagas", schema: "requests");
    }
}
