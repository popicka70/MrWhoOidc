using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MrWhoOidc.Auth.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddOverlayPartialUniqueIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_UserAssistanceSessions_TargetOpSessionId",
                table: "UserAssistanceSessions");

            migrationBuilder.CreateIndex(
                name: "UX_UserImpersonationSessions_Active_Actor",
                table: "UserImpersonationSessions",
                column: "ActorUserAccountId",
                unique: true,
                filter: "\"Status\" = 0");

            migrationBuilder.CreateIndex(
                name: "UX_UserImpersonationSessions_Active_Target",
                table: "UserImpersonationSessions",
                column: "TargetUserId",
                unique: true,
                filter: "\"Status\" = 0");

            migrationBuilder.CreateIndex(
                name: "UX_UserAssistanceSessions_Active_Helper",
                table: "UserAssistanceSessions",
                column: "HelperUserAccountId",
                unique: true,
                filter: "\"Status\" = 1");

            migrationBuilder.CreateIndex(
                name: "UX_UserAssistanceSessions_Open_Requester",
                table: "UserAssistanceSessions",
                column: "RequesterUserId",
                unique: true,
                filter: "\"Status\" IN (0, 1)");

            migrationBuilder.CreateIndex(
                name: "UX_UserAssistanceSessions_TargetOpSessionId",
                table: "UserAssistanceSessions",
                column: "TargetOpSessionId",
                unique: true,
                filter: "\"TargetOpSessionId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "UX_TenantSupportAccessSessions_Active_PlatformAdmin",
                table: "TenantSupportAccessSessions",
                column: "PlatformAdminUserAccountId",
                unique: true,
                filter: "\"Status\" = 0");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "UX_UserImpersonationSessions_Active_Actor",
                table: "UserImpersonationSessions");

            migrationBuilder.DropIndex(
                name: "UX_UserImpersonationSessions_Active_Target",
                table: "UserImpersonationSessions");

            migrationBuilder.DropIndex(
                name: "UX_UserAssistanceSessions_Active_Helper",
                table: "UserAssistanceSessions");

            migrationBuilder.DropIndex(
                name: "UX_UserAssistanceSessions_Open_Requester",
                table: "UserAssistanceSessions");

            migrationBuilder.DropIndex(
                name: "UX_UserAssistanceSessions_TargetOpSessionId",
                table: "UserAssistanceSessions");

            migrationBuilder.DropIndex(
                name: "UX_TenantSupportAccessSessions_Active_PlatformAdmin",
                table: "TenantSupportAccessSessions");

            migrationBuilder.CreateIndex(
                name: "IX_UserAssistanceSessions_TargetOpSessionId",
                table: "UserAssistanceSessions",
                column: "TargetOpSessionId");
        }
    }
}
