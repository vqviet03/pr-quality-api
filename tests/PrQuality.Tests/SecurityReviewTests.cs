using System.Text.Json;
using PrQuality.Review;

namespace PrQuality.Tests;

/// <summary>
/// The security pass: fixed rules catch known patterns without AI; the agent traces each risk from source to sink, a second agent
/// tries to disprove it, and the run records what every checklist category's status was.
/// </summary>
public sealed class SecurityReviewTests(ApiFactory f) : IClassFixture<ApiFactory>
{
    [Theory]
    [InlineData("secret.private_key", "keys/id.pem", "-----BEGIN RSA PRIVATE KEY-----")]
    [InlineData("secret.token", "src/config.ts", "const t = 'ghp_abcdefghijklmnopqrstuvwxyz0123456789';")]
    [InlineData("secret.assignment", "src/db.cs", "var password = \"S3cretPassw0rd\";")]
    [InlineData("injection.sql_interpolation", "src/Repo.cs", "db.Database.ExecuteSqlRaw($\"DELETE FROM t WHERE id = {id}\");")]
    [InlineData("injection.sql_interpolation", "src/repo.ts", "await pool.query(`SELECT * FROM users WHERE name = '${name}'`);")]
    [InlineData("injection.shell", "src/run.js", "execSync(`git log ${branch}`);")]
    [InlineData("injection.eval", "src/calc.js", "return eval(expr);")]
    [InlineData("xss.raw_html", "src/View.tsx", "<div dangerouslySetInnerHTML={{ __html: body }} />")]
    [InlineData("xss.iframe_no_sandbox", "src/Preview.tsx", "<iframe src={url} title=\"preview\" />")]
    [InlineData("tls.disabled", "src/http.ts", "const agent = new https.Agent({ rejectUnauthorized: false });")]
    [InlineData("cors.any_origin", "src/Program.cs", "p.AllowAnyOrigin().AllowAnyHeader();")]
    [InlineData("crypto.weak_hash", "src/hash.py", "h = hashlib.md5(data)")]
    [InlineData("crypto.insecure_random", "src/token.js", "const token = Math.random().toString(36);")]
    [InlineData("deser.unsafe", "src/load.py", "obj = pickle.loads(body)")]
    [InlineData("redirect.unvalidated", "src/login.js", "res.redirect(req.query.next);")]
    [InlineData("storage.secret_in_local_storage", "src/auth.ts", "localStorage.setItem('accessToken', t);")]
    public void A_rule_catches_its_pattern(string rule, string path, string line) =>
        Assert.Contains(SecurityRules.Scan(path, $"// before\n{line}\n// after"), h => h.Rule.Id == rule && h.Line == 2);

    [Theory]
    [InlineData("src/Repo.cs", "db.Database.ExecuteSql($\"DELETE FROM t WHERE id = {id}\");")]          // parameterized
    [InlineData("src/Preview.tsx", "<iframe sandbox=\"allow-scripts\" src={url} />")]                     // sandboxed
    [InlineData("docs/setup.md", "password = \"S3cretPassw0rd\"")]                                        // documentation
    [InlineData("tests/auth.test.ts", "const password = \"S3cretPassw0rd\";")]                           // test data
    [InlineData("src/run.js", "execSync(`git log ${branch}`); // prq-ignore-security reviewed")]          // explicitly accepted
    [InlineData("src/cfg.ts", "const key = 'sk-ant-admin01-test';")]                                      // not a real token shape
    public void A_rule_stays_quiet_on_safe_code(string path, string line) =>
        Assert.Empty(SecurityRules.Scan(path, line));

    [Fact]
    public void Only_the_lines_a_pull_request_adds_are_checked() =>
        Assert.Empty(SecurityRules.Scan("src/calc.js", "return eval(expr);\nconst ok = 1;", new HashSet<int> { 2 }));

    [Fact]
    public void Every_rule_and_category_is_named_and_mapped_to_a_CWE()
    {
        Assert.Equal(SecurityChecklist.All.Count, SecurityChecklist.All.Select(c => c.Id).Distinct().Count());
        Assert.All(SecurityChecklist.All, c => Assert.StartsWith("CWE-", c.Cwe));
        Assert.All(SecurityRules.All, r => Assert.Contains(SecurityChecklist.All, c => c.Id == r.CategoryId));
    }

    [Fact]
    public async Task A_pull_request_gets_traced_security_findings_rule_findings_and_a_coverage_report()
    {
        var (owner, prId) = await Flows.Reviewed(f);
        var handler = "const { execSync } = require('child_process');\n" +
                      "app.get('/export', (req, res) => {\n" +
                      "  const name = req.query.name;\n" +
                      "  const out = execSync('zip ' + name);\n" +
                      "  res.send(out);\n" +
                      "});\n";
        var probe = "app.get('/probe', (req, res) => {\n  const host = req.query.host;\n  exec('ping ' + host); // prq-test:false-positive\n});\n";
        var config = "module.exports = { token: 'ghp_abcdefghijklmnopqrstuvwxyz0123456789' };\n";
        var push = await (await owner.Post("/v1/dev/fake-git/push", new
        {
            serverId = Flows.Server, repo = Flows.Repo, branch = "feature/question-group", message = "Export endpoint",
            files = new Dictionary<string, string?> { ["server/export.js"] = handler, ["server/probe.js"] = probe, ["server/config.js"] = config },
        })).Data();
        var sha = push.GetProperty("sha").GetString()!;
        await Flows.WaitReview(owner, sha, 180);

        var items = (await owner.GetData($"/v1/pulls/{prId}/findings")).GetProperty("items").EnumerateArray().ToList();
        // Traced by the security agent: CWE, source → sink, attack, fix, confirmed by the second agent.
        var injection = items.Single(x => x.GetProperty("filePath").GetString() == "server/export.js" && x.GetProperty("category").GetString() == "security");
        Assert.Equal("critical", injection.GetProperty("severity").GetString());
        var detail = injection.GetProperty("security");
        Assert.Equal("CWE-78", detail.GetProperty("cwe").GetString());
        Assert.Equal(3, detail.GetProperty("source").GetProperty("line").GetInt32());
        Assert.Equal(4, detail.GetProperty("sink").GetProperty("line").GetInt32());
        Assert.True(detail.GetProperty("trace").GetArrayLength() >= 2);
        Assert.False(string.IsNullOrEmpty(detail.GetProperty("attack").GetString()));
        Assert.False(string.IsNullOrEmpty(detail.GetProperty("fix").GetString()));
        Assert.StartsWith("confirmed", detail.GetProperty("refutation").GetString());
        Assert.Equal("high", detail.GetProperty("confidence").GetString());

        // Found without AI: a real-looking token.
        var token = items.Single(x => x.GetProperty("filePath").GetString() == "server/config.js");
        Assert.Equal("rule", token.GetProperty("origin").GetString());
        Assert.Equal("secret.token", token.GetProperty("security").GetProperty("ruleId").GetString());

        // Disproved by the second agent: not reported, but listed as rejected with the reason.
        Assert.DoesNotContain(items, x => x.GetProperty("filePath").GetString() == "server/probe.js" && x.GetProperty("origin").GetString() == "ai");
        var pull = await owner.GetData($"/v1/pulls/{prId}");
        var report = pull.GetProperty("latestRun").GetProperty("security");
        Assert.Contains(report.GetProperty("rejected").EnumerateArray(), r => r.GetProperty("path").GetString() == "server/probe.js");

        // Every checklist category has a status; the fixed rules that ran are listed.
        var coverage = report.GetProperty("coverage").EnumerateArray().ToList();
        Assert.Equal(SecurityChecklist.All.Count, coverage.Count);
        Assert.All(coverage, c => Assert.Contains(c.GetProperty("status").GetString(), new[] { "checked", "not_applicable", "not_checked" }));
        Assert.Equal(SecurityRules.All.Count, report.GetProperty("rules").GetArrayLength());
        Assert.True(report.GetProperty("filesScanned").GetInt32() >= 3);

        // The token is removed: the next review finds the rule finding fixed.
        var tokenCode = token.GetProperty("code").GetString();
        var fix = await (await owner.Post("/v1/dev/fake-git/push", new
        {
            serverId = Flows.Server, repo = Flows.Repo, branch = "feature/question-group", message = "Read token from env",
            files = new Dictionary<string, string?> { ["server/config.js"] = "module.exports = { token: process.env.GH_TOKEN };\n" },
        })).Data();
        await Flows.WaitReview(owner, fix.GetProperty("sha").GetString(), 180);
        var after = (await owner.GetData($"/v1/pulls/{prId}/findings")).GetProperty("items").EnumerateArray();
        Assert.Equal("resolved", after.Single(x => x.GetProperty("code").GetString() == tokenCode).GetProperty("status").GetString());
    }
}

public sealed class SecurityScanTests(ApiFactory f) : IClassFixture<ApiFactory>
{
    [Fact]
    public async Task A_repository_scan_runs_the_security_pass_and_reports_its_coverage()
    {
        var (owner, _) = await Flows.Reviewed(f);
        var handler = "app.post('/convert', (req, res) => {\n  const file = req.body.file;\n  execSync('convert ' + file);\n});\n";
        await owner.Post("/v1/dev/fake-git/push", new { serverId = Flows.Server, repo = Flows.Repo, branch = "develop", message = "convert", files = new Dictionary<string, string?> { ["server/convert.js"] = handler, ["server/keys.js"] = "const k = 'AKIAABCDEFGHIJKLMNOP';\n" } });
        var url = $"/v1/repos/{Api.DemoSeed.RepoId}";
        await (await owner.Post($"{url}/scan", new { options = new { focus = new[] { "security" }, targets = new[] { "code" } } })).Data();
        var done = await Http.Eventually(() => owner.GetData($"{url}/scan"), v => v.GetProperty("runs").EnumerateArray().Any(r => r.GetProperty("status").GetString() == "Completed"
            && r.GetProperty("security").ValueKind == JsonValueKind.Object), 180);
        var run = done.GetProperty("runs").EnumerateArray().First(r => r.GetProperty("security").ValueKind == JsonValueKind.Object);
        var report = run.GetProperty("security");
        Assert.Equal(SecurityChecklist.All.Count, report.GetProperty("coverage").GetArrayLength());
        Assert.True(report.GetProperty("filesInScope").GetInt32() >= report.GetProperty("filesScanned").GetInt32());
        var findings = (await owner.GetData($"/v1/pulls/{done.GetProperty("scanId").GetString()}/findings")).GetProperty("items").EnumerateArray().ToList();
        Assert.Contains(findings, x => x.GetProperty("filePath").GetString() == "server/convert.js" && x.GetProperty("security").GetProperty("cwe").GetString() == "CWE-78");
        Assert.Contains(findings, x => x.GetProperty("filePath").GetString() == "server/keys.js" && x.GetProperty("origin").GetString() == "rule");
    }
}
