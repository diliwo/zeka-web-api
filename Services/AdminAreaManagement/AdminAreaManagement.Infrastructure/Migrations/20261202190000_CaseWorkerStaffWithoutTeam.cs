using AdminAreaManagement.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace AdminAreaManagement.Infrastructure.Migrations;

[DbContext(typeof(DeploymentDbContext))]
[Migration("20261202190000_CaseWorkerStaffWithoutTeam")]
public sealed class CaseWorkerStaffWithoutTeam : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("""
            SET LOCAL ROLE zeka_adminarea_owner;
            ALTER TABLE public."StaffMembers"
              ALTER COLUMN "TeamId" DROP NOT NULL,
              ALTER COLUMN "FirstName" TYPE character varying(100),
              ALTER COLUMN "LastName" TYPE character varying(100),
              ALTER COLUMN "UserName" TYPE character varying(256);
            """);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new NotSupportedException("The staff compatibility expansion cannot be reversed without inspecting existing profiles.");
}
