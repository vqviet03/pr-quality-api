namespace PrQuality.Access;

/// <summary>Built-in roles of an organization. The owner is the top-level manager: every permission, fixed, not editable.</summary>
public static class Roles
{
    public const string Owner = "owner", Admin = "admin", ProjectAdmin = "project_admin", Approver = "approver", Member = "member", Operator = "operator", Viewer = "viewer";
    public static readonly string[] All = [Owner, Admin, ProjectAdmin, Approver, Member, Operator, Viewer];
    public static bool IsBuiltin(string key) => All.Contains(key);
}

/// <param name="Reserved">Only the owner (top-level manager) has it: it is never shown as grantable and never stored for another role.</param>
public sealed record PermissionDef(string Key, string Group, bool Reserved = false);

/// <summary>
/// Every permission of the system, one per function, grouped for the role editor. Each function checks its own permission;
/// managing permissions is itself permission-controlled, and nobody can give what they do not have.
/// </summary>
public static class Permissions
{
    // Organization and members
    public const string OrgSettings = "org.settings.edit";
    public const string MembersView = "members.view", MembersInvite = "members.invite", MembersRemove = "members.remove";
    // Roles and permissions
    public const string RolesView = "roles.view", RolesCreate = "roles.create", RolesEdit = "roles.edit", RolesDelete = "roles.delete", RolesAssign = "roles.assign";
    // Git servers
    public const string GitServersView = "git_servers.view", GitServersCreate = "git_servers.create", GitServersEdit = "git_servers.edit";
    // Projects (organization side; the repository's own roles and the Git permission narrow them per repository)
    public const string ProjectConnect = "project.connect", ProjectSettings = "project.settings", ReviewTrigger = "review.trigger",
        FixScope = "fix.approve_scope", FixPublish = "fix.approve_publish", RunboxOpen = "runbox.open";
    // AI providers
    public const string AiProvidersView = "ai.providers.view", AiProvidersEdit = "ai.providers.edit", AiSettingsEdit = "ai.settings.edit", AiQuotasEdit = "ai.quotas.edit";
    // AI agents: who sees them, and who changes each part of them
    public const string AgentsView = "agents.view", AgentsProfile = "agents.profile.edit", AgentsPersona = "agents.persona.edit", AgentsModel = "agents.model.edit",
        AgentsToggle = "agents.toggle", AgentsGroups = "agents.groups.manage";
    // Skills (versioned instructions attached to agents)
    public const string SkillsView = "skills.view", SkillsCreate = "skills.create", SkillsEdit = "skills.edit", SkillsDelete = "skills.delete",
        SkillsAttach = "skills.attach", SkillsRestore = "skills.restore", SkillsMandatory = "skills.mandatory";
    // Usage and costs
    public const string UsageView = "usage.view", CostsView = "costs.view", CostsConnections = "costs.connections.manage", CostsAlerts = "costs.alerts.ack";
    // Operations
    public const string OpsHealth = "ops.health.view", OpsJobsRetry = "ops.jobs.retry", OpsRunnerEdit = "ops.runner.edit", AuditView = "audit.view";
    // Reserved for the owner
    public const string SecretsManage = "system.secrets", RetentionManage = "system.retention", ManagerAccounts = "system.manager_accounts",
        OwnerTransfer = "system.owner", ProjectRoleTemplates = "system.project_roles";

    public static readonly PermissionDef[] Catalog =
    [
        new(OrgSettings, "organization"),
        new(MembersView, "members"), new(MembersInvite, "members"), new(MembersRemove, "members"),
        new(RolesView, "roles"), new(RolesCreate, "roles"), new(RolesEdit, "roles"), new(RolesDelete, "roles"), new(RolesAssign, "roles"),
        new(GitServersView, "git_servers"), new(GitServersCreate, "git_servers"), new(GitServersEdit, "git_servers"),
        new(ProjectConnect, "projects"), new(ProjectSettings, "projects"), new(ReviewTrigger, "projects"), new(RunboxOpen, "projects"),
        new(FixScope, "projects"), new(FixPublish, "projects"),
        new(AiProvidersView, "ai_providers"), new(AiProvidersEdit, "ai_providers"), new(AiSettingsEdit, "ai_providers"), new(AiQuotasEdit, "ai_providers"),
        new(AgentsView, "agents"), new(AgentsProfile, "agents"), new(AgentsPersona, "agents"), new(AgentsModel, "agents"), new(AgentsToggle, "agents"), new(AgentsGroups, "agents"),
        new(SkillsView, "skills"), new(SkillsCreate, "skills"), new(SkillsEdit, "skills"), new(SkillsDelete, "skills"), new(SkillsAttach, "skills"),
        new(SkillsRestore, "skills"), new(SkillsMandatory, "skills"),
        new(UsageView, "usage"), new(CostsView, "usage"), new(CostsConnections, "usage"), new(CostsAlerts, "usage"),
        new(OpsHealth, "operations"), new(OpsJobsRetry, "operations"), new(OpsRunnerEdit, "operations"), new(AuditView, "operations"),
        new(SecretsManage, "system", true), new(RetentionManage, "system", true), new(ManagerAccounts, "system", true),
        new(OwnerTransfer, "system", true), new(ProjectRoleTemplates, "system", true),
    ];

    /// <summary>Permissions added by other modules (AI agents, skills…) at startup, so the catalog lists every function.</summary>
    private static readonly List<PermissionDef> Extra = [];
    public static void Register(params PermissionDef[] defs) { lock (Extra) foreach (var d in defs) if (!Extra.Any(x => x.Key == d.Key) && !Catalog.Any(x => x.Key == d.Key)) Extra.Add(d); }
    public static IReadOnlyList<PermissionDef> Everything { get { lock (Extra) return [.. Catalog, .. Extra]; } }

    public static string[] All => Everything.Select(p => p.Key).ToArray();
    public static string[] Grantable => Everything.Where(p => !p.Reserved).Select(p => p.Key).ToArray();
    public static bool IsReserved(string key) => Everything.Any(p => p.Key == key && p.Reserved);

    /// <summary>Defaults for a new organization (the owner is not stored: it always has everything).</summary>
    public static Dictionary<string, string[]> Defaults => new()
    {
        [Roles.Admin] = Grantable,
        [Roles.ProjectAdmin] = [ProjectConnect, ProjectSettings, ReviewTrigger, FixScope, FixPublish, RunboxOpen, UsageView, CostsView, AgentsView, SkillsView],
        [Roles.Approver] = [ReviewTrigger, FixScope, FixPublish, RunboxOpen],
        // Repository actions are decided by the user's live Git permission (read/write/admin); the app role only narrows them.
        [Roles.Member] = [ProjectConnect, ProjectSettings, ReviewTrigger, FixScope, FixPublish, RunboxOpen, AgentsView, SkillsView],
        [Roles.Operator] = [OpsHealth, OpsJobsRetry, AuditView, UsageView, CostsView],
        [Roles.Viewer] = [],
    };

    /// <summary>Extra defaults other modules give to built-in roles (e.g. agents for admins).</summary>
    private static readonly Dictionary<string, List<string>> ExtraDefaults = [];
    public static void RegisterDefaults(string role, params string[] keys) { lock (ExtraDefaults) { if (!ExtraDefaults.TryGetValue(role, out var l)) ExtraDefaults[role] = l = []; l.AddRange(keys.Except(l)); } }
    public static string[] DefaultsFor(string role)
    {
        var d = Defaults.GetValueOrDefault(role) ?? [];
        lock (ExtraDefaults) return role == Roles.Admin ? Grantable : [.. d, .. ExtraDefaults.GetValueOrDefault(role) ?? []];
    }
}
