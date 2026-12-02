using System.Collections.Frozen;

namespace AuthManager.Core.Organisations;

/// <summary>Version 1 of the accepted, centrally owned tenant permission catalogue.</summary>
public static class TenantPermissions
{
    public const string OrganisationExport = "Organisations.Export";
    public const string ClientManageAssignments = "Clients.ManageAssignments";

    private static readonly string[] View = ["Clients.ViewAssigned", "Clients.ViewAll"];
    private static readonly string[] AdministrationView =
        ["TeamConfiguration.View", "Partners.View", "PartnerDocuments.View"];
    private static readonly string[] Contribution = ["Partners.Manage", "PartnerDocuments.Import"];
    private static readonly string[] Administration =
        ["Clients.Delete", "TeamConfiguration.ManageTeams", "TeamConfiguration.ManageStaffProfiles",
         "TeamConfiguration.ManageMemberships", "Partners.Delete", "PartnerDocuments.Delete"];

    private static FrozenSet<string> Permissions(params IEnumerable<string>[] groups) =>
        groups.SelectMany(group => group).Append("ReferenceData.View").ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenDictionary<string, FrozenSet<string>> Grants =
        new Dictionary<string, FrozenSet<string>>(StringComparer.Ordinal)
        {
            ["LimitedViewer"] = Permissions(["Clients.ViewAssigned"]),
            ["LimitedEditor"] = Permissions(["Clients.ViewAssigned", "Clients.Create", "Clients.EditAssigned"]),
            ["Viewer"] = Permissions(View, AdministrationView),
            ["Contributor"] = Permissions(View, AdministrationView, Contribution,
                ["Clients.Create", "Clients.EditAssigned", "Clients.ImportExport"]),
            ["Editor"] = Permissions(View, AdministrationView, Contribution,
                ["Clients.Create", "Clients.EditAssigned", "Clients.EditAll", "Clients.ImportExport"]),
            ["Admin"] = Permissions(View, AdministrationView, Contribution, Administration,
                ["Clients.Create", "Clients.EditAssigned", "Clients.EditAll", "Clients.ImportExport"]),
            ["Owner"] = Permissions(View, AdministrationView, Contribution, Administration,
                ["Clients.Create", "Clients.EditAssigned", "Clients.EditAll", "Clients.ImportExport",
                 OrganisationExport, "Organisations.Close"]),
            // Workers receive only projection authority, without the human-role
            // helper's automatic ReferenceData.View grant.
            [PermissionSet.StaffProjectionWorkerCode] = new[] { "TeamConfiguration.ManageStaffProfiles" }
                .ToFrozenSet(StringComparer.Ordinal)
        }.ToFrozenDictionary(StringComparer.Ordinal);

    private static readonly FrozenSet<string> OwnerWithAssignmentAuthority =
        Grants["Owner"].Append(ClientManageAssignments).ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenSet<string> AdminWithAssignmentAuthority =
        Grants["Admin"].Append(ClientManageAssignments).ToFrozenSet(StringComparer.Ordinal);

    public static IReadOnlySet<string>? Resolve(string roleCode) =>
        Grants.GetValueOrDefault(roleCode);

    // Persisted worker observations must match the exact approved identity.
    // Preserve the existing human-role catalogue resolution behavior.
    public static IReadOnlySet<string>? Resolve(Guid permissionSetId, string roleCode)
    {
        if (permissionSetId == PermissionSet.StaffProjectionWorkerId
            || StringComparer.Ordinal.Equals(roleCode, PermissionSet.StaffProjectionWorkerCode))
            return permissionSetId == PermissionSet.StaffProjectionWorkerId
                && StringComparer.Ordinal.Equals(roleCode, PermissionSet.StaffProjectionWorkerCode)
                    ? Resolve(roleCode) : null;

        if (permissionSetId == PermissionSet.OrganisationOwnerId
            && StringComparer.Ordinal.Equals(roleCode, "Owner"))
            return OwnerWithAssignmentAuthority;

        if (permissionSetId == PermissionSet.OrganisationAdministratorId
            && StringComparer.Ordinal.Equals(roleCode, "Admin"))
            return AdminWithAssignmentAuthority;

        return Resolve(roleCode);
    }

    public static bool IsKnown(string permission) =>
        StringComparer.Ordinal.Equals(permission, ClientManageAssignments)
        || Grants.Values.Any(permissions => permissions.Contains(permission));

    /// <summary>
    /// Bounded v1 delegation contract. The persistence model is generic, but only the
    /// organisation export permission may currently be delegated to an Admin membership.
    /// </summary>
    public static bool IsExplicitGrantAllowed(string roleCode, string permission) =>
        StringComparer.Ordinal.Equals(roleCode, "Admin")
        && StringComparer.Ordinal.Equals(permission, OrganisationExport);
}
