using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CallCadence.API.Migrations
{
    /// <inheritdoc />
    public partial class AddOAuthConfigurations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "OAuthConfigurationId",
                table: "ApiCalls",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "OAuthConfigurationId",
                table: "ApiCallArchives",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "OAuthConfigurations",
                columns: table => new
                {
                    PkId = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Name = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    AuthenticationType = table.Column<int>(type: "int", nullable: false),
                    Authority = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: true),
                    TokenEndpoint = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: true),
                    ClientId = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    Username = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    EncryptedSecret = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    Scope = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                    ModifiedAt = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OAuthConfigurations", x => x.PkId);
                    table.UniqueConstraint("AK_OAuthConfigurations_Id", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ApiCalls_OAuthConfigurationId",
                table: "ApiCalls",
                column: "OAuthConfigurationId");

            migrationBuilder.CreateIndex(
                name: "IX_OAuthConfigurations_Name",
                table: "OAuthConfigurations",
                column: "Name",
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_ApiCalls_OAuthConfigurations_OAuthConfigurationId",
                table: "ApiCalls",
                column: "OAuthConfigurationId",
                principalTable: "OAuthConfigurations",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_ApiCalls_OAuthConfigurations_OAuthConfigurationId",
                table: "ApiCalls");

            migrationBuilder.DropTable(
                name: "OAuthConfigurations");

            migrationBuilder.DropIndex(
                name: "IX_ApiCalls_OAuthConfigurationId",
                table: "ApiCalls");

            migrationBuilder.DropColumn(
                name: "OAuthConfigurationId",
                table: "ApiCalls");

            migrationBuilder.DropColumn(
                name: "OAuthConfigurationId",
                table: "ApiCallArchives");
        }
    }
}
