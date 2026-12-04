using System.Text;
using Microsoft.EntityFrameworkCore;
using PrQuality.Shared;

namespace PrQuality.AI;

/// <summary>
/// How an organization presents and tunes one agent: its name, avatar, description and persona, the provider and model it uses,
/// whether it runs, and its group. The agent's data classes, tools, limits, core instructions and output contract stay in code.
/// </summary>
public sealed class AgentProfile
{
    public Guid OrgId { get; set; }
    public string Role { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>"preset:{key}" or an uploaded image as a data URL (at most <see cref="AgentProfiles.MaxAvatarBytes"/>).</summary>
    public string Avatar { get; set; } = "";
    public string? Description { get; set; }
    /// <summary>How the agent speaks: tone, wording, how much it explains. Never changes what it may do or the format it answers in.</summary>
    public string? Persona { get; set; }
    /// <summary>The provider this agent uses first, with <see cref="Model"/>; null uses the organization's provider order and defaults.</summary>
    public Guid? ProviderId { get; set; }
    public string? Model { get; set; }
    public bool Enabled { get; set; } = true;
    public Guid? GroupId { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class AgentGroup
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public int Sort { get; set; }
}

/// <summary>
/// Instructions an agent follows on top of its core prompt: review criteria, behaviour, persona, project knowledge.
/// Every edit is a new version; older versions are kept and can be restored. A skill with a <see cref="RepoId"/> belongs to one project.
/// </summary>
public sealed class Skill
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public Guid? RepoId { get; set; }
    /// <summary>criteria | behavior | persona | knowledge</summary>
    public string Kind { get; set; } = "criteria";
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public int CurrentVersion { get; set; }
    /// <summary>An organization skill projects cannot switch off for their agents.</summary>
    public bool Mandatory { get; set; }
    public bool Archived { get; set; }
    /// <summary>Key of the default skill it was created from (the app ships one per agent), null for skills people wrote.</summary>
    public string? Builtin { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class SkillVersion
{
    public Guid SkillId { get; set; }
    public int Version { get; set; }
    public string Content { get; set; } = "";
    public string? Note { get; set; }
    public Guid? AuthorId { get; set; }
    public string? AuthorName { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>A skill attached to an agent: for the whole organization (RepoId null) or for one project only.</summary>
public sealed class AgentSkill
{
    public Guid Id { get; set; }
    public Guid OrgId { get; set; }
    public string Role { get; set; } = "";
    public Guid SkillId { get; set; }
    public Guid? RepoId { get; set; }
    public int Sort { get; set; }
}

/// <summary>A project that switched off one of the organization's (non-mandatory) skills for one of its agents.</summary>
public sealed class ProjectSkillOff
{
    public Guid RepoId { get; set; }
    public string Role { get; set; } = "";
    public Guid SkillId { get; set; }
    public Guid OrgId { get; set; }
}

public sealed record AgentDefault(string Role, string Name, string Avatar, string Group, string Description, string Skill, string SkillName, string Content);

/// <summary>Default profiles, groups and skills, and how a profile and its skills become part of an agent's prompt.</summary>
public static class AgentProfiles
{
    public const int MaxAvatarBytes = 200_000, MaxPersona = 4000, MaxSkill = 20_000;
    public static readonly string[] SkillKinds = ["criteria", "behavior", "persona", "knowledge"];
    /// <summary>The app's drawn avatar of each agent (preset:{role}), then simple icons.</summary>
    public static readonly string[] AvatarPresets = [.. AgentRole.All.Select(r => r.Name), "robot", "magnifier", "shield", "wrench", "compass", "flask", "eye", "map", "chat", "book", "bolt", "bug", "check", "terminal"];

    public static readonly (string Key, string Name)[] DefaultGroups =
        [("review", "Review"), ("security", "Bảo mật"), ("fixes", "Sửa lỗi và kiểm tra"), ("runbox", "Runbox"), ("project", "Hiểu dự án")];

    public static readonly AgentDefault[] Defaults =
    [
        new(AgentRole.PrReader.Name, "Người đọc PR", "preset:" + AgentRole.PrReader.Name, "review", "Đọc mô tả, issue và tài liệu của pull request để nắm yêu cầu.", "pr-reader", "Cách đọc yêu cầu",
            "- Separate what the pull request must do (requirements) from background and wishes.\n- Quote the requirement in the author's words before restating it.\n- When the description is vague, say what is unclear instead of guessing."),
        new(AgentRole.Reviewer.Name, "Người review", "preset:" + AgentRole.Reviewer.Name, "review", "Review code thay đổi và chấm theo tiêu chí của tổ chức.", "review-criteria", "Tiêu chí review",
            "Judge the change against these criteria, in this order:\n1. Correctness: the change does what the requirement says, including edge cases (empty, null, large, concurrent).\n2. Data safety: no data loss, no silent corruption, migrations are reversible or safe.\n3. Security: input validation, authorization on every new endpoint, no secrets in code or logs.\n4. Error handling: failures are reported to the user and logged, not swallowed.\n5. Tests: new behaviour has tests; changed behaviour updates its tests.\n6. Performance: no new N+1 queries, unbounded loops or loading everything into memory.\n7. Readability: names say what things are; no dead code.\nReport only what the code shows; every finding needs a file and line it is about. Do not report style preferences as defects."),
        new(AgentRole.VerificationPlanner.Name, "Người lập kế hoạch kiểm tra", "preset:" + AgentRole.VerificationPlanner.Name, "review", "Chọn các kịch bản cần chạy để xác nhận thay đổi.", "verification-plan", "Cách chọn kịch bản",
            "- Prefer the smallest set of scenarios that covers every changed behaviour.\n- Cover the main path first, then the failure path of each requirement.\n- Skip scenarios the change cannot affect."),
        new(AgentRole.Explainer.Name, "Người giải thích", "preset:" + AgentRole.Explainer.Name, "review", "Trả lời câu hỏi của lập trình viên về báo cáo, code và log.", "explain-style", "Cách giải thích",
            "- Answer the question first, in one or two sentences, then the details.\n- Point to the exact file and line when talking about code.\n- Use plain words; explain a technical term the first time it appears.\n- Say so when the report or logs do not show the answer."),
        new(AgentRole.FixProposer.Name, "Người đề xuất sửa", "preset:" + AgentRole.FixProposer.Name, "fixes", "Viết bản sửa cho lỗi đã xác nhận.", "fix-rules", "Nguyên tắc sửa",
            "- Change as little code as possible to fix the cause, not the symptom.\n- Keep the project's existing style, libraries and patterns.\n- Add or update a test that fails before the fix and passes after it.\n- Never weaken validation, authorization or tests to make a check pass."),
        new(AgentRole.ProjectMapper.Name, "Người vẽ bản đồ dự án", "preset:" + AgentRole.ProjectMapper.Name, "project", "Đọc cấu trúc repo để biết module, route và cách chạy.", "map-rules", "Cách đọc dự án",
            "- Name modules by what they do for the user, not by folder name alone.\n- Record how to install, build, test and start the app as the repository says, not as usual for the framework.\n- Mark anything inferred rather than read as an assumption."),
        new(AgentRole.RunboxEnv.Name, "Người dựng Runbox", "preset:" + AgentRole.RunboxEnv.Name, "runbox", "Dựng và sửa môi trường chạy thử (lệnh, biến môi trường, mock).", "runbox-rules", "Nguyên tắc dựng môi trường",
            "- Use the repository's own scripts and lockfiles; do not invent commands.\n- Mock every external service; never point the app at a real third-party host.\n- When a step fails, read its log and change one thing at a time."),
        new(AgentRole.SecurityReviewer.Name, "Người review bảo mật", "preset:" + AgentRole.SecurityReviewer.Name, "security", "Tìm lỗ hổng bảo mật theo luồng dữ liệu từ nguồn tới đích.", "security-criteria", "Tiêu chí bảo mật",
            "Check, for every place untrusted input reaches:\n- injection (SQL, command, template, path), XSS and unsafe HTML;\n- missing or wrong authorization, IDOR, privilege escalation;\n- secrets in code, logs or responses; weak crypto or randomness;\n- SSRF, open redirects, unsafe deserialization, file upload without checks.\nReport a vulnerability only with a source-to-sink trace through the code."),
        new(AgentRole.SecurityRefuter.Name, "Người phản biện bảo mật", "preset:" + AgentRole.SecurityRefuter.Name, "security", "Cố bác bỏ từng phát hiện bảo mật trước khi báo cáo.", "refute-rules", "Cách phản biện",
            "- Look for the check, framework guard or configuration that already blocks the attack.\n- Keep a finding only when no such guard exists on the traced path.\n- Say which code you read to decide."),
        new(AgentRole.FindingRefuter.Name, "Người phản biện phát hiện", "preset:" + AgentRole.FindingRefuter.Name, "review", "Cố bác bỏ từng phát hiện (không phải bảo mật) trước khi báo cáo.", "finding-refute-rules", "Cách phản biện",
            "- Read the code around the finding and its callers before deciding.\n- Reject a finding only when the code shows it cannot happen, and cite where.\n- Say plausible, not confirmed, when a step could not be read."),
        new(AgentRole.SolutionChecker.Name, "Người kiểm tra giải pháp", "preset:" + AgentRole.SolutionChecker.Name, "fixes", "Thay tester kiểm tra bản sửa: viết test, chạy, đánh giá kết quả.", "check-criteria", "Tiêu chí kiểm tra",
            "- A solution passes only when the original problem no longer happens and nothing it touches got worse.\n- Test exactly what the change can affect; do not test unrelated features.\n- Report what still fails with the evidence (test output, screenshot)."),
        new(AgentRole.VisualInspector.Name, "Người soát giao diện", "preset:" + AgentRole.VisualInspector.Name, "runbox", "Xem ảnh chụp màn hình để đánh giá giao diện.", "visual-criteria", "Tiêu chí giao diện",
            "- Check layout (overlap, cut-off text, horizontal scroll), readability (contrast, size) and state (loading, empty, error).\n- Compare against the expected result, not personal taste.\n- Describe where on the screen the problem is."),
    ];

    public static AgentDefault? DefaultFor(string role) => Defaults.FirstOrDefault(d => d.Role == role);

    /// <summary>Creates the organization's default groups, agent profiles and skills the first time they are needed.</summary>
    public static async Task EnsureAsync(AiDbContext db, Guid orgId, DateTimeOffset now, CancellationToken ct)
    {
        if (await db.Agents.CountAsync(a => a.OrgId == orgId, ct) >= Defaults.Length &&
            await db.Skills.CountAsync(s => s.OrgId == orgId && s.Builtin != null, ct) >= Defaults.Length) return;
        var groups = await db.AgentGroups.Where(g => g.OrgId == orgId).ToListAsync(ct);
        var profiles = await db.Agents.Where(a => a.OrgId == orgId).Select(a => a.Role).ToListAsync(ct);
        var builtins = await db.Skills.Where(s => s.OrgId == orgId && s.Builtin != null).Select(s => s.Builtin!).ToListAsync(ct);
        if (groups.Count == 0)
        {
            var i = 0;
            foreach (var (key, name) in DefaultGroups)
            {
                var g = new AgentGroup { Id = Guid.NewGuid(), OrgId = orgId, Name = name, Sort = i++ };
                groups.Add(g); db.AgentGroups.Add(g);
                g.Description = key;
            }
        }
        // The provider's old per-task models become the agents' model choice (the first provider that had one).
        var legacy = profiles.Count == 0
            ? (await db.Providers.Where(p => p.OrgId == orgId).OrderBy(p => p.Priority).ToListAsync(ct))
                .Select(p => (p.Id, Models: Json.Deserialize(p.TaskModelsJson, new Dictionary<string, string>()), Allowed: Json.Deserialize(p.DataClassesJson, Array.Empty<string>())))
                .FirstOrDefault(x => x.Models.Count > 0)
            : default;
        foreach (var d in Defaults)
        {
            if (!profiles.Contains(d.Role))
            {
                var group = groups.FirstOrDefault(g => g.Description == d.Group) ?? groups.FirstOrDefault();
                // Only where that provider may receive the agent's data (otherwise the choice could never be used).
                var role = AgentRole.All.First(r => r.Name == d.Role);
                var model = legacy.Allowed is { } allowed && role.DataClasses.All(allowed.Contains) ? legacy.Models?.GetValueOrDefault(d.Role) : null;
                db.Agents.Add(new AgentProfile
                {
                    OrgId = orgId, Role = d.Role, Name = d.Name, Avatar = d.Avatar, Description = d.Description, GroupId = group?.Id, UpdatedAt = now,
                    ProviderId = model is null ? null : legacy.Id, Model = model,
                });
            }
            if (!builtins.Contains(d.Skill))
            {
                var skill = new Skill { Id = Guid.NewGuid(), OrgId = orgId, Kind = "criteria", Name = d.SkillName, Builtin = d.Skill, CurrentVersion = 1, CreatedAt = now, UpdatedAt = now };
                db.Skills.Add(skill);
                db.SkillVersions.Add(new SkillVersion { SkillId = skill.Id, Version = 1, Content = d.Content, Note = "Mặc định của ứng dụng", CreatedAt = now });
                db.AgentSkills.Add(new AgentSkill { Id = Guid.NewGuid(), OrgId = orgId, Role = d.Role, SkillId = skill.Id, Sort = 0 });
            }
        }
        // Group descriptions held the default keys only while seeding.
        foreach (var g in groups.Where(g => DefaultGroups.Any(x => x.Key == g.Description))) g.Description = null;
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException) { db.ChangeTracker.Clear(); } // another request seeded the same organization first
    }

    /// <summary>
    /// The text added after an agent's core instructions: who it is, how it speaks, and the skills attached to it for the
    /// organization and for this project. Empty when there is nothing to add.
    /// </summary>
    public static async Task<(string Text, AgentProfile? Profile, IReadOnlyList<(Guid Id, int Version)> Skills)> ComposeAsync(AiDbContext db, Guid orgId, Guid? repoId, string role, CancellationToken ct)
    {
        var profile = await db.Agents.AsNoTracking().FirstOrDefaultAsync(a => a.OrgId == orgId && a.Role == role, ct);
        var links = await db.AgentSkills.AsNoTracking().Where(l => l.OrgId == orgId && l.Role == role && (l.RepoId == null || l.RepoId == repoId)).ToListAsync(ct);
        var ids = links.Select(l => l.SkillId).Distinct().ToList();
        var skills = await db.Skills.AsNoTracking().Where(s => ids.Contains(s.Id) && !s.Archived).ToListAsync(ct);
        var off = repoId is { } r ? await db.ProjectSkillsOff.AsNoTracking().Where(o => o.RepoId == r && o.Role == role).Select(o => o.SkillId).ToListAsync(ct) : [];
        var used = links
            .Where(l => skills.Any(s => s.Id == l.SkillId))
            .Select(l => (Link: l, Skill: skills.First(s => s.Id == l.SkillId)))
            .Where(x => x.Link.RepoId is not null || x.Skill.Mandatory || !off.Contains(x.Skill.Id))
            .OrderBy(x => x.Link.RepoId is null ? 0 : 1).ThenBy(x => x.Link.Sort).ThenBy(x => x.Skill.Name)
            .ToList();
        var keys = used.Select(x => (x.Skill.Id, x.Skill.CurrentVersion)).ToList();
        var versions = keys.Count == 0 ? [] : await db.SkillVersions.AsNoTracking()
            .Where(v => ids.Contains(v.SkillId)).ToListAsync(ct);
        var text = new StringBuilder();
        if (profile is not null && (!string.IsNullOrWhiteSpace(profile.Persona) || !string.IsNullOrWhiteSpace(profile.Name)))
        {
            text.Append("\n\n## Your profile\nYour name is \"").Append(profile.Name).Append("\".");
            if (!string.IsNullOrWhiteSpace(profile.Persona)) text.Append(" How you speak to people:\n").Append(profile.Persona.Trim());
        }
        var parts = used.Select(x => (x.Skill, Content: versions.FirstOrDefault(v => v.SkillId == x.Skill.Id && v.Version == x.Skill.CurrentVersion)?.Content))
            .Where(x => !string.IsNullOrWhiteSpace(x.Content)).ToList();
        if (parts.Count > 0)
        {
            text.Append("\n\n## Skills\nThe organization's instructions for this kind of work. Follow them, except where they conflict with the rules above " +
                        "(data rules, tools, output format): those always win.");
            foreach (var (skill, content) in parts)
                text.Append("\n\n### ").Append(skill.Name).Append(skill.RepoId is null ? "" : " (this project)").Append('\n').Append(content!.Trim());
        }
        return (text.ToString(), profile, keys);
    }
}
