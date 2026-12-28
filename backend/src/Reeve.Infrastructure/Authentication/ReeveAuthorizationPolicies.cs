using Microsoft.AspNetCore.Authorization;
using Reeve.Contracts;
using Reeve.Domain.Permissions;

namespace Reeve.Infrastructure.Authentication;

public static class ReeveAuthorizationPolicies
{
    public const string HelpersRead = "HelpersRead";
    public const string HelpersControl = "HelpersControl";
    public const string OwnerSelfService = "OwnerSelfService";

    public static void Add(AuthorizationOptions options)
    {
        var acceptedSchemes = new[] { PatAuthenticationDefaults.CookieOrPatSchemeName };

        void AddPermissionPolicy(string policyName, string permissionCode)
        {
            options.AddPolicy(policyName, policy =>
            {
                policy.AuthenticationSchemes = acceptedSchemes;
                policy.RequireAuthenticatedUser();
                policy.RequireClaim(AuthenticationConstants.TokenTypeClaim, AuthenticationConstants.AccessTokenType);
                policy.RequireClaim(AuthenticationConstants.PermissionsClaim, permissionCode);
            });
        }

        options.AddPolicy(AuthorizationPolicies.AccessToken, policy =>
        {
            policy.AuthenticationSchemes = acceptedSchemes;
            policy.RequireAuthenticatedUser();
            policy.RequireClaim(AuthenticationConstants.TokenTypeClaim, AuthenticationConstants.AccessTokenType);
        });

        options.AddPolicy(OwnerSelfService, policy =>
        {
            policy.AuthenticationSchemes = acceptedSchemes;
            policy.RequireAuthenticatedUser();
            policy.RequireClaim(AuthenticationConstants.TokenTypeClaim, AuthenticationConstants.AccessTokenType);
            policy.RequireAssertion(context => TokenPrincipalScope.StandsInForOwner(context.User));
        });

        AddPermissionPolicy(PermissionCodes.AutomationsManage, PermissionCodes.AutomationsManage);
        AddPermissionPolicy(PermissionCodes.ScenesManage, PermissionCodes.ScenesManage);
        AddPermissionPolicy(PermissionCodes.DevicesView, PermissionCodes.DevicesView);
        AddPermissionPolicy(PermissionCodes.DevicesControl, PermissionCodes.DevicesControl);
        AddPermissionPolicy(PermissionCodes.DevicesManage, PermissionCodes.DevicesManage);

        void AddAnyPermissionPolicy(string policyName, params string[] permissionCodes)
        {
            options.AddPolicy(policyName, policy =>
            {
                policy.AuthenticationSchemes = acceptedSchemes;
                policy.RequireAuthenticatedUser();
                policy.RequireClaim(AuthenticationConstants.TokenTypeClaim, AuthenticationConstants.AccessTokenType);
                policy.RequireAssertion(context =>
                    permissionCodes.Any(code => context.User.HasClaim(AuthenticationConstants.PermissionsClaim, code)));
            });
        }

        AddAnyPermissionPolicy("ScenesView", PermissionCodes.ScenesManage, PermissionCodes.ScenesControl);

        AddPermissionPolicy(AuthorizationPolicies.IntegrationsManage, PermissionCodes.IntegrationsManage);
        AddAnyPermissionPolicy(AuthorizationPolicies.IntegrationsView, [.. PermissionCodes.IntegrationViewers]);
        AddPermissionPolicy(PermissionCodes.SecretsBind, PermissionCodes.SecretsBind);
        AddPermissionPolicy(PermissionCodes.UsersManage, PermissionCodes.UsersManage);
        AddPermissionPolicy(PermissionCodes.HomeManage, PermissionCodes.HomeManage);
        AddPermissionPolicy(PermissionCodes.RoomsManage, PermissionCodes.RoomsManage);
        options.AddPolicy(PermissionCodes.LocationsView, policy =>
        {
            policy.AuthenticationSchemes = acceptedSchemes;
            policy.RequireAuthenticatedUser();
            policy.RequireClaim(AuthenticationConstants.TokenTypeClaim, AuthenticationConstants.AccessTokenType);
            policy.RequireAssertion(context =>
                context.User.HasClaim(AuthenticationConstants.PermissionsClaim, PermissionCodes.HomeManage) ||
                context.User.HasClaim(AuthenticationConstants.PermissionsClaim, PermissionCodes.LocationsView));
        });
        AddPermissionPolicy(PermissionCodes.UtilityView, PermissionCodes.UtilityView);
        AddPermissionPolicy(PermissionCodes.UtilityManage, PermissionCodes.UtilityManage);
        AddPermissionPolicy(PermissionCodes.DashboardsManage, PermissionCodes.DashboardsManage);
        AddPermissionPolicy(PermissionCodes.DashboardsEdit, PermissionCodes.DashboardsEdit);
        AddPermissionPolicy(PermissionCodes.DashboardsView, PermissionCodes.DashboardsView);
        AddPermissionPolicy(PermissionCodes.NotificationsSend, PermissionCodes.NotificationsSend);
        AddPermissionPolicy(PermissionCodes.AuditView, PermissionCodes.AuditView);
        AddPermissionPolicy(PermissionCodes.BlueprintsRepositoriesManage, PermissionCodes.BlueprintsRepositoriesManage);
        AddPermissionPolicy(PermissionCodes.BlueprintsInstall, PermissionCodes.BlueprintsInstall);
        AddPermissionPolicy(PermissionCodes.WidgetsRepositoriesManage, PermissionCodes.WidgetsRepositoriesManage);
        AddPermissionPolicy(PermissionCodes.WidgetsInstall, PermissionCodes.WidgetsInstall);
        AddPermissionPolicy("WorkflowsRollback", PermissionCodes.WorkflowsVersionsRollback);
        AddPermissionPolicy(PermissionCodes.HelpersManage, PermissionCodes.HelpersManage);
        AddAnyPermissionPolicy(HelpersRead, PermissionCodes.HelpersManage, PermissionCodes.DashboardsView);
        AddAnyPermissionPolicy(HelpersControl, PermissionCodes.HelpersManage, PermissionCodes.DevicesControl);
        AddPermissionPolicy(PermissionCodes.GeofencesView, PermissionCodes.GeofencesView);
        AddPermissionPolicy(PermissionCodes.GeofencesManage, PermissionCodes.GeofencesManage);
        AddPermissionPolicy(PermissionCodes.CamerasMediaView, PermissionCodes.CamerasMediaView);
        AddPermissionPolicy(PermissionCodes.CamerasMediaManage, PermissionCodes.CamerasMediaManage);
        AddPermissionPolicy(PermissionCodes.BabyMonitorManage, PermissionCodes.BabyMonitorManage);
        AddPermissionPolicy(PermissionCodes.WorkloadsApprove, PermissionCodes.WorkloadsApprove);

        options.AddPolicy(WorkloadRestAuthenticationDefaults.WorkloadRestSelfPolicy, policy =>
        {
            policy.AuthenticationSchemes = new[] { WorkloadRestAuthenticationDefaults.CookieOrPatOrWorkloadRestSchemeName };
            policy.RequireAuthenticatedUser();
            policy.RequireClaim(AuthenticationConstants.TokenTypeClaim, WorkloadRestAuthenticationDefaults.TokenType);
        });
    }
}
