using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Reeve.Infrastructure.Migrations;

public partial class PluginSignaturesMlDsa65 : Migration
{
    private const string OfficialTrustedKeyId = "0ff1c1a1-0000-4000-8000-000000000002";

    private const string OfficialEd25519Key = "cBRVRW8USjsP1GEff8x7fynepDJlyamt4Y05VY2//I8=";

    private const string OfficialMlDsa65Key = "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";

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // CONTRACT (expand 1.4.0): full stop, builds one release back read the key columns this drops and replaces
        migrationBuilder.Sql($"DELETE FROM integration.trusted_signing_keys WHERE \"Id\" <> '{OfficialTrustedKeyId}';");

        migrationBuilder.Sql("UPDATE integration.plugin_installations SET \"SignatureStatus\" = 3 WHERE \"SignatureStatus\" = 1;");

        migrationBuilder.Sql("UPDATE integration.plugin_installations SET \"StagedSignatureStatus\" = 3 WHERE \"StagedSignatureStatus\" = 1;");

        migrationBuilder.Sql("UPDATE integration.plugin_instances SET \"SignatureStatus\" = 3 WHERE \"SignatureStatus\" = 1;");

        migrationBuilder.Sql($"UPDATE integration.plugin_repositories SET \"PublicKeyEd25519\" = NULL WHERE \"PublicKeyEd25519\" = '{OfficialEd25519Key}';");

        migrationBuilder.Sql("UPDATE integration.plugin_repositories SET \"ProposedByIndexId\" = NULL, \"ProposedAtUtc\" = NULL, \"ProposedSignedByIdentifier\" = NULL;");

        migrationBuilder.AddColumn<string>(
            name: "PublicKeyMlDsa65",
            schema: "integration",
            table: "plugin_repositories",
            type: "character varying(2604)",
            maxLength: 2604,
            nullable: true);

        migrationBuilder.Sql("UPDATE integration.plugin_repositories SET \"PublicKeyMlDsa65\" = \"PublicKeyEd25519\" WHERE \"PublicKeyEd25519\" IS NOT NULL;");

        migrationBuilder.DropIndex(
            name: "IX_trusted_signing_keys_PublicKeyEd25519",
            schema: "integration",
            table: "trusted_signing_keys");

        migrationBuilder.DropColumn(
            name: "PublicKeyEd25519",
            schema: "integration",
            table: "trusted_signing_keys");

        migrationBuilder.DropColumn(
            name: "PublicKeyEd25519",
            schema: "integration",
            table: "plugin_repositories");

        migrationBuilder.DropColumn(
            name: "PublisherPublicKeyEd25519",
            schema: "integration",
            table: "resource_indexes");

        migrationBuilder.DropColumn(
            name: "ProposedPublicKeyEd25519",
            schema: "integration",
            table: "plugin_repositories");

        migrationBuilder.DropColumn(
            name: "VerifyingPublicKeyEd25519",
            schema: "integration",
            table: "plugin_instances");

        migrationBuilder.DropColumn(
            name: "StagedVerifyingPublicKeyEd25519",
            schema: "integration",
            table: "plugin_installations");

        migrationBuilder.DropColumn(
            name: "VerifyingPublicKeyEd25519",
            schema: "integration",
            table: "plugin_installations");

        migrationBuilder.AddColumn<string>(
            name: "PublicKeyMlDsa65",
            schema: "integration",
            table: "trusted_signing_keys",
            type: "character varying(2604)",
            maxLength: 2604,
            nullable: false,
            defaultValue: "");

        migrationBuilder.AddColumn<string>(
            name: "PublisherPublicKeyMlDsa65",
            schema: "integration",
            table: "resource_indexes",
            type: "character varying(2604)",
            maxLength: 2604,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "ProposedPublicKeyMlDsa65",
            schema: "integration",
            table: "plugin_repositories",
            type: "character varying(2604)",
            maxLength: 2604,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "VerifyingPublicKeyMlDsa65",
            schema: "integration",
            table: "plugin_instances",
            type: "character varying(2604)",
            maxLength: 2604,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "StagedVerifyingPublicKeyMlDsa65",
            schema: "integration",
            table: "plugin_installations",
            type: "character varying(2604)",
            maxLength: 2604,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "VerifyingPublicKeyMlDsa65",
            schema: "integration",
            table: "plugin_installations",
            type: "character varying(2604)",
            maxLength: 2604,
            nullable: true);

        migrationBuilder.UpdateData(
            schema: "integration",
            table: "plugin_instances",
            keyColumn: "Id",
            keyValue: new Guid("5751e300-0000-4000-8000-000000000001"),
            column: "VerifyingPublicKeyMlDsa65",
            value: null);

        migrationBuilder.UpdateData(
            schema: "integration",
            table: "trusted_signing_keys",
            keyColumn: "Id",
            keyValue: new Guid(OfficialTrustedKeyId),
            column: "PublicKeyMlDsa65",
            value: OfficialMlDsa65Key);

        migrationBuilder.CreateIndex(
            name: "IX_trusted_signing_keys_PublicKeyMlDsa65",
            schema: "integration",
            table: "trusted_signing_keys",
            column: "PublicKeyMlDsa65",
            unique: true,
            filter: "\"RevokedAtUtc\" IS NULL");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_trusted_signing_keys_PublicKeyMlDsa65",
            schema: "integration",
            table: "trusted_signing_keys");

        migrationBuilder.DropColumn(
            name: "PublicKeyMlDsa65",
            schema: "integration",
            table: "trusted_signing_keys");

        migrationBuilder.DropColumn(
            name: "PublicKeyMlDsa65",
            schema: "integration",
            table: "plugin_repositories");

        migrationBuilder.DropColumn(
            name: "PublisherPublicKeyMlDsa65",
            schema: "integration",
            table: "resource_indexes");

        migrationBuilder.DropColumn(
            name: "ProposedPublicKeyMlDsa65",
            schema: "integration",
            table: "plugin_repositories");

        migrationBuilder.DropColumn(
            name: "VerifyingPublicKeyMlDsa65",
            schema: "integration",
            table: "plugin_instances");

        migrationBuilder.DropColumn(
            name: "StagedVerifyingPublicKeyMlDsa65",
            schema: "integration",
            table: "plugin_installations");

        migrationBuilder.DropColumn(
            name: "VerifyingPublicKeyMlDsa65",
            schema: "integration",
            table: "plugin_installations");

        migrationBuilder.AddColumn<string>(
            name: "PublicKeyEd25519",
            schema: "integration",
            table: "trusted_signing_keys",
            type: "character varying(44)",
            maxLength: 44,
            nullable: false,
            defaultValue: "");

        migrationBuilder.AddColumn<string>(
            name: "PublicKeyEd25519",
            schema: "integration",
            table: "plugin_repositories",
            type: "character varying(44)",
            maxLength: 44,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "PublisherPublicKeyEd25519",
            schema: "integration",
            table: "resource_indexes",
            type: "character varying(44)",
            maxLength: 44,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "ProposedPublicKeyEd25519",
            schema: "integration",
            table: "plugin_repositories",
            type: "character varying(44)",
            maxLength: 44,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "VerifyingPublicKeyEd25519",
            schema: "integration",
            table: "plugin_instances",
            type: "character varying(44)",
            maxLength: 44,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "StagedVerifyingPublicKeyEd25519",
            schema: "integration",
            table: "plugin_installations",
            type: "character varying(44)",
            maxLength: 44,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "VerifyingPublicKeyEd25519",
            schema: "integration",
            table: "plugin_installations",
            type: "character varying(44)",
            maxLength: 44,
            nullable: true);

        migrationBuilder.UpdateData(
            schema: "integration",
            table: "trusted_signing_keys",
            keyColumn: "Id",
            keyValue: new Guid(OfficialTrustedKeyId),
            column: "PublicKeyEd25519",
            value: OfficialEd25519Key);

        migrationBuilder.CreateIndex(
            name: "IX_trusted_signing_keys_PublicKeyEd25519",
            schema: "integration",
            table: "trusted_signing_keys",
            column: "PublicKeyEd25519",
            unique: true,
            filter: "\"RevokedAtUtc\" IS NULL");
    }
}
