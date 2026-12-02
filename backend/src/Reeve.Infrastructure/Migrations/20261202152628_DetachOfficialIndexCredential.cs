using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Reeve.Infrastructure.Migrations;

public partial class DetachOfficialIndexCredential : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(
            "UPDATE integration.resource_indexes SET \"CredentialId\" = NULL "
            + "WHERE \"CredentialId\" = '0ff1c1a1-0000-4000-8000-000000000001';");
        migrationBuilder.Sql(
            "UPDATE integration.plugin_repositories SET \"CredentialId\" = NULL "
            + "WHERE \"CredentialId\" = '0ff1c1a1-0000-4000-8000-000000000001';");
        migrationBuilder.Sql(
            "UPDATE widgets.widget_repositories SET \"CredentialId\" = NULL "
            + "WHERE \"CredentialId\" = '0ff1c1a1-0000-4000-8000-000000000001';");
        migrationBuilder.Sql(
            "UPDATE blueprints.blueprint_repositories SET \"CredentialId\" = NULL "
            + "WHERE \"CredentialId\" = '0ff1c1a1-0000-4000-8000-000000000001';");
    }
}
