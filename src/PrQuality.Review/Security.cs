using System.Text.RegularExpressions;
using PrQuality.AI;
using PrQuality.Shared;

namespace PrQuality.Review;

/// <summary>
/// One kind of security risk the security review must look at. Every pass goes through all of them and says, per category,
/// whether it was checked, does not apply, or could not be checked — so a report never claims more than was looked at.
/// </summary>
public sealed record SecurityCategory(string Id, string Name, string Cwe, string Question);

public static class SecurityChecklist
{
    public static readonly IReadOnlyList<SecurityCategory> All =
    [
        new("access_control", "Phân quyền / truy cập đối tượng", "CWE-284, CWE-639, CWE-862",
            "Does every endpoint, handler, job and webhook check that this caller may act on this specific object (not only that they are signed in)? Can an id from the request reach another user's or organization's data?"),
        new("authentication_session", "Xác thực, phiên, OAuth, CSRF", "CWE-287, CWE-352, CWE-384, CWE-613",
            "Login and OAuth: is the state bound to the browser that started the flow (cookie), are tokens and sessions checked, rotated and expired, are state-changing requests protected against CSRF, are cookies Secure/HttpOnly/SameSite?"),
        new("injection", "Injection (SQL, lệnh, template, eval)", "CWE-89, CWE-78, CWE-94, CWE-917",
            "Is untrusted data concatenated or interpolated into SQL, shell commands, templates, eval/Function, queries or interpreters instead of being passed as parameters?"),
        new("path_filesystem", "Đường dẫn, file, symlink", "CWE-22, CWE-59, CWE-73",
            "Are file paths from users, repositories, archives or tools checked against `..`, absolute paths, symlinks and hard links (also ones created later by code that runs), zip slip and shared temp files?"),
        new("ssrf_outbound", "SSRF / gọi mạng ra ngoài", "CWE-918",
            "Can input choose a URL, host or port the server then requests (including redirects, DNS rebinding, cloud metadata and internal services)?"),
        new("xss_origin", "XSS, iframe, tách origin", "CWE-79, CWE-1021, CWE-346",
            "Is untrusted HTML/Markdown/SVG rendered without escaping (dangerouslySetInnerHTML, innerHTML)? Is untrusted code or content shown in an iframe or page on the same origin as the signed-in app, without sandbox or CSP?"),
        new("open_redirect", "Chuyển hướng mở", "CWE-601",
            "Can a return URL, next parameter or redirect target send the user to another site?"),
        new("secrets_crypto", "Bí mật và mật mã", "CWE-798, CWE-327, CWE-330, CWE-208, CWE-312",
            "Are secrets hard-coded, logged, returned or stored in plain text? Are random values for tokens cryptographically secure, secret comparisons constant-time, algorithms current?"),
        new("untrusted_execution", "Chạy code không tin cậy / sandbox", "CWE-250, CWE-653, CWE-269",
            "Where code from pull requests, users or AI runs: is it isolated (process, filesystem, network, privileges, root), limited (time, memory, disk) and kept away from secrets and the app's own credentials?"),
        new("unsafe_parsing", "Deserialization, parser, ReDoS", "CWE-502, CWE-611, CWE-1333, CWE-776",
            "Is untrusted input deserialized into types, parsed as XML with external entities, matched by catastrophic regexes or parsed without size limits?"),
        new("concurrency_idempotency", "Race condition, idempotency, lease", "CWE-362, CWE-367, CWE-841",
            "With concurrent requests, retries and at-least-once delivery (webhooks, queues, jobs): is work marked done only after it succeeded, is every write fenced by the current owner/lease, can a check and its use be raced (TOCTOU)?"),
        new("resource_limits", "Giới hạn tài nguyên / DoS", "CWE-400, CWE-770, CWE-1284",
            "Are sizes, counts, pagination, uploads, loops and outbound calls bounded? Are expensive operations rate-limited per user?"),
        new("data_exposure", "Lộ dữ liệu", "CWE-200, CWE-532, CWE-209",
            "Do responses, logs, errors, URLs or caches reveal other users' data, tokens, personal data or internals (stack traces, SQL)?"),
        new("client_state", "Trạng thái phía client", "CWE-488, CWE-668",
            "In the browser or app: is state (caches, cursors, stores, subscriptions) reset when the user, session, tenant or selected object changes, so data never mixes between them? Is anything sensitive kept in localStorage?"),
        new("config_dependencies", "Cấu hình và thư viện", "CWE-16, CWE-942, CWE-1104, CWE-295",
            "Insecure defaults: debug on, permissive CORS, TLS checks disabled, outdated or vulnerable dependencies, missing security headers?"),
        new("business_logic", "Logic nghiệp vụ", "CWE-840, CWE-841",
            "Can a state machine, quota, approval, payment or workflow step be skipped, repeated or reordered to get something not allowed?"),
    ];

    public static string Prompt() => string.Join("\n", All.Select(c => $"- {c.Id} ({c.Cwe}): {c.Question}"));
}

/// <summary>A place in the code on the path from where untrusted data enters to where it does harm.</summary>
public sealed record SecurityPoint(string Path, int Line, string? Note = null);

/// <summary>What the security review stores with a finding so it can be understood, reproduced and fixed later.</summary>
public sealed record SecurityDetail(string? CategoryId, string? Cwe, SecurityPoint? Source, SecurityPoint? Sink, List<SecurityPoint> Trace,
    string? Attack, string? Preconditions, string? Fix, string Confidence, string? Refutation, string? RuleId);

public sealed record SecurityCoverage(string Category, string Status, string? Note);
public sealed record SecurityRejected(string Title, string? Path, int? Line, string Reason);

/// <summary>
/// What one security pass covered: the trust boundaries it found, each checklist category's status, the fixed rules that ran,
/// the findings it rejected after trying to disprove them, and the files in and out of its reach.
/// </summary>
public sealed record SecurityReport(string Scope, List<string> Boundaries, List<SecurityCoverage> Coverage, List<string> Rules, List<SecurityRejected> Rejected,
    int FilesInScope, int FilesScanned, List<string> FilesRead, List<string> NotCovered, string? Model = null)
{
    public static SecurityReport Empty(string scope) => new(scope, [], [], [], [], 0, 0, [], []);
}

// ---------------------------------------------------------------------------------------------------------------------
// Fixed rules: cheap, deterministic patterns that run on every pass, with or without AI.
// ---------------------------------------------------------------------------------------------------------------------

public sealed record SecurityRule(string Id, string Title, string CategoryId, string Cwe, string Severity, Regex Pattern, string[] Extensions, bool SkipTests, string Why, string Fix);
public sealed record RuleHit(SecurityRule Rule, string Path, int Line, string Text)
{
    public string Fingerprint => Hashing.Sha256Hex($"rule|{Rule.Id}|{Path}|{Text.Trim()}");
}

public static class SecurityRules
{
    private static readonly string[] Code = [".cs", ".js", ".jsx", ".ts", ".tsx", ".mjs", ".cjs", ".py", ".go", ".java", ".kt", ".rb", ".php", ".rs", ".swift", ".scala"];
    private static readonly string[] Any = [];
    private static readonly string[] Web = [".js", ".jsx", ".ts", ".tsx", ".mjs", ".cjs", ".html", ".vue", ".svelte"];
    private const RegexOptions O = RegexOptions.Compiled | RegexOptions.CultureInvariant;

    public static readonly IReadOnlyList<SecurityRule> All =
    [
        new("secret.private_key", "Khóa riêng tư nằm trong code", "secrets_crypto", "CWE-798", "critical",
            new(@"-----BEGIN (RSA |EC |DSA |OPENSSH |PGP )?PRIVATE KEY-----", O), Any, false,
            "Khóa riêng tư được commit vào repository: ai đọc được repository là có khóa.", "Xóa khóa khỏi code và lịch sử Git, thu hồi khóa, nạp từ kho bí mật."),
        new("secret.token", "Token/API key thật nằm trong code", "secrets_crypto", "CWE-798", "critical",
            new(@"(ghp_[A-Za-z0-9]{36}|github_pat_[A-Za-z0-9_]{40,}|gho_[A-Za-z0-9]{36}|sk-ant-(api|admin)\d{2}-[A-Za-z0-9_\-]{20,}|sk-[A-Za-z0-9]{40,}|AKIA[0-9A-Z]{16}|xox[baprs]-[A-Za-z0-9-]{10,}|AIza[0-9A-Za-z_\-]{35}|npg_[A-Za-z0-9]{12,})", O), Any, false,
            "Chuỗi có dạng token thật của một dịch vụ (GitHub, Anthropic, AWS, Slack, Google, Neon).", "Thu hồi token ngay, xóa khỏi code và lịch sử Git, nạp từ biến môi trường hoặc kho bí mật."),
        new("secret.assignment", "Mật khẩu/khóa gán cứng", "secrets_crypto", "CWE-798", "high",
            new(@"(?i)\b(password|passwd|secret|api[_-]?key|access[_-]?token|client[_-]?secret)\b\s*[:=]\s*[""'][^""'\s]{8,}[""']", O), Code, true,
            "Giá trị bí mật được gán cứng trong mã nguồn.", "Đọc giá trị từ cấu hình bí mật; không commit giá trị thật."),
        new("injection.sql_interpolation", "SQL ghép chuỗi từ biến", "injection", "CWE-89", "high",
            new(@"(ExecuteSqlRaw|FromSqlRaw|SqlQueryRaw)\w*\s*\(\s*\$""|\.(query|execute|raw)\s*\(\s*`[^`]*\$\{|\b(execute|executemany)\s*\(\s*f[""']|""\s*(SELECT|INSERT|UPDATE|DELETE)\b[^""]*""\s*\+", O), Code, true,
            "Câu SQL được dựng bằng nội suy/ghép chuỗi: nếu giá trị đến từ người dùng thì có thể chèn SQL.", "Dùng tham số (ExecuteSql/FromSql có interpolation an toàn, placeholder $1/?) thay vì ghép chuỗi."),
        new("injection.shell", "Chạy lệnh shell với chuỗi động", "injection", "CWE-78", "high",
            new(@"\b(execSync|exec)\s*\(\s*`[^`]*\$\{|child_process\.\w+\(\s*`[^`]*\$\{|subprocess\.\w+\([^)]*shell\s*=\s*True|\bos\.system\s*\(|""/bin/(ba)?sh""\s*,\s*""-c""|Arguments\s*=\s*\$""", O), Code, true,
            "Lệnh shell được dựng từ chuỗi có biến: giá trị không tin cậy có thể chèn lệnh.", "Truyền từng đối số riêng (argv), không qua shell; kiểm tra danh sách giá trị cho phép."),
        new("injection.eval", "eval / new Function", "injection", "CWE-95", "high",
            new(@"(?<![\w.])eval\s*\(|new\s+Function\s*\(", O), Web, true,
            "Chạy chuỗi như mã JavaScript.", "Bỏ eval; dùng JSON.parse hoặc bảng ánh xạ hàm."),
        new("xss.raw_html", "Chèn HTML thô", "xss_origin", "CWE-79", "medium",
            new(@"dangerouslySetInnerHTML|\.innerHTML\s*=|\.outerHTML\s*=|document\.write\s*\(|v-html\s*=", O), Web, true,
            "HTML được chèn trực tiếp: nếu nội dung đến từ người dùng, repository hoặc AI thì có thể chạy script (XSS).", "Hiển thị dạng text, hoặc làm sạch bằng thư viện (DOMPurify) với danh sách thẻ cho phép."),
        new("xss.iframe_no_sandbox", "iframe không có sandbox", "xss_origin", "CWE-1021", "medium",
            new(@"<iframe(?![^>]*\bsandbox\b)|component\s*=\s*[""']iframe[""'](?![^>]*\bsandbox\b)", O), Web, true,
            "iframe không giới hạn quyền: nội dung bên trong (code của PR, trang ngoài) có thể chạy script cùng quyền với trang nếu cùng origin.", "Thêm sandbox (không kèm allow-same-origin cho nội dung không tin cậy) và phục vụ nội dung từ origin riêng."),
        new("tls.disabled", "Tắt kiểm tra chứng chỉ TLS", "config_dependencies", "CWE-295", "high",
            new(@"rejectUnauthorized\s*:\s*false|NODE_TLS_REJECT_UNAUTHORIZED\s*=\s*['""]?0|ServerCertificateCustomValidationCallback\s*=\s*[^;]*=>\s*true|DangerousAcceptAnyServerCertificateValidator|verify\s*=\s*False|InsecureSkipVerify\s*:\s*true", O), Code, true,
            "Bỏ qua kiểm tra chứng chỉ: kẻ đứng giữa có thể đọc và sửa dữ liệu.", "Giữ kiểm tra chứng chỉ; dùng CA riêng nếu cần."),
        new("cors.any_origin", "CORS cho mọi origin", "config_dependencies", "CWE-942", "medium",
            new(@"AllowAnyOrigin\s*\(\s*\)|SetIsOriginAllowed\s*\(\s*_\s*=>\s*true\s*\)|Access-Control-Allow-Origin[""']?\s*[:,]\s*[""']\*[""']|origin\s*:\s*(true|[""']\*[""'])", O), Code, true,
            "Mọi trang web đều gọi được API (nguy hiểm nếu kèm cookie hoặc dữ liệu riêng).", "Chỉ cho phép đúng các origin của ứng dụng."),
        new("crypto.weak_hash", "Hàm băm yếu", "secrets_crypto", "CWE-327", "low",
            new(@"\b(MD5|SHA1)\s*\.\s*(Create|HashData)\b|createHash\s*\(\s*[""'](md5|sha1)[""']|hashlib\.(md5|sha1)\s*\(", O), Code, true,
            "MD5/SHA-1 không còn an toàn cho mật khẩu, chữ ký hay token.", "Dùng SHA-256 trở lên; với mật khẩu dùng Argon2/bcrypt/PBKDF2."),
        new("crypto.insecure_random", "Số ngẫu nhiên không an toàn cho bí mật", "secrets_crypto", "CWE-330", "medium",
            new(@"(?i)(token|secret|password|nonce|session|otp|key)\w*\s*[:=][^;\n]*(Math\.random\(\)|new\s+Random\s*\(|random\.(random|randint)\()", O), Code, true,
            "Giá trị bí mật sinh bằng bộ sinh số ngẫu nhiên đoán được.", "Dùng crypto.randomUUID/getRandomValues, RandomNumberGenerator, secrets."),
        new("deser.unsafe", "Deserialize không an toàn", "unsafe_parsing", "CWE-502", "high",
            new(@"BinaryFormatter|TypeNameHandling\s*\.\s*(All|Auto|Objects)|pickle\.loads?\s*\(|yaml\.load\s*\((?![^)]*SafeLoader)|ObjectInputStream", O), Code, true,
            "Deserialize dữ liệu không tin cậy có thể dựng đối tượng tùy ý và chạy mã.", "Dùng định dạng dữ liệu thuần (JSON) với kiểu cố định; với YAML dùng safe_load."),
        new("redirect.unvalidated", "Chuyển hướng tới URL lấy từ request", "open_redirect", "CWE-601", "medium",
            new(@"(Redirect|redirect)\s*\(\s*(req|request|Request)\.(query|Query|params|body)\b|location\.href\s*=\s*[^;]*(searchParams|location\.search|params\.get)", O), Code, true,
            "Đích chuyển hướng lấy thẳng từ request: có thể đưa người dùng sang trang lừa đảo.", "Chỉ cho phép đường dẫn nội bộ (bắt đầu bằng một dấu /) hoặc danh sách host cho phép."),
        new("storage.secret_in_local_storage", "Lưu token trong localStorage", "client_state", "CWE-922", "medium",
            new(@"localStorage\.setItem\s*\(\s*[""'][^""']*(token|secret|jwt|session|password)[^""']*[""']", RegexOptions.IgnoreCase | O), Web, true,
            "Token trong localStorage bị mọi script trên trang đọc được (XSS là lộ phiên).", "Giữ phiên trong cookie HttpOnly; nếu phải lưu thì chỉ trong bộ nhớ."),
    ];

    private static bool IsTest(string path) => Regex.IsMatch(path, @"(^|/)(tests?|e2e|__tests__|spec|fixtures?|testdata)/|\.(spec|test)\.\w+$|Tests?\.cs$", RegexOptions.IgnoreCase);
    private static bool IsDoc(string path) => Regex.IsMatch(path, @"\.(md|txt|rst|example|sample)$|(^|/)docs?/", RegexOptions.IgnoreCase);

    /// <summary>Rule hits in one file; only on <paramref name="lines"/> when given (the lines a pull request adds).</summary>
    public static List<RuleHit> Scan(string path, string content, IReadOnlySet<int>? lines = null)
    {
        var hits = new List<RuleHit>();
        if (IsDoc(path)) return hits;
        var ext = Path.GetExtension(path).ToLowerInvariant();
        var test = IsTest(path);
        var text = content.Split('\n');
        for (var i = 0; i < text.Length; i++)
        {
            if (lines is not null && !lines.Contains(i + 1)) continue;
            var line = text[i];
            if (line.Length > 2000 || line.Contains("prq-ignore-security", StringComparison.Ordinal)) continue;
            foreach (var r in All)
            {
                if (r.Extensions.Length > 0 && !r.Extensions.Contains(ext)) continue;
                if (r.SkipTests && test) continue;
                if (r.Pattern.IsMatch(line)) hits.Add(new RuleHit(r, path, i + 1, line.Length > 300 ? line[..300] : line));
            }
        }
        return hits;
    }

    public static SecurityDetail Detail(RuleHit h) => new(h.Rule.CategoryId, h.Rule.Cwe, null, new SecurityPoint(h.Path, h.Line, h.Text.Trim()), [new SecurityPoint(h.Path, h.Line, h.Text.Trim())],
        null, null, h.Rule.Fix, "pattern", null, h.Rule.Id);
}

// ---------------------------------------------------------------------------------------------------------------------
// The AI security pass: threat model → checklist → findings with a source-to-sink trace → an adversarial check of each one.
// ---------------------------------------------------------------------------------------------------------------------

public sealed record SecurityAgentFinding(string Title, string Summary, string? Severity, string? Category, string? Cwe, string? Path, int? Line, int? EndLine,
    SecurityPoint? Source, SecurityPoint? Sink, List<SecurityPoint>? Trace, string? Attack, string? Preconditions, string? Fix, string? Confidence, ChangeAnchor? Change = null);
public sealed record SecurityAgentOutput(List<string>? Boundaries, List<SecurityCoverage>? Coverage, List<SecurityAgentFinding>? Findings);
public sealed record RefuterVerdict(int Index, string Verdict, string? Reason);
public sealed record RefuterOutput(List<RefuterVerdict>? Verdicts);

/// <summary>The contract of a security pass (checked by <see cref="SecurityAnswerRules"/> before it is used).</summary>
public sealed record SecurityAnswer(List<string> Boundaries, List<SecurityCoverageAnswer> Coverage, List<SecurityFindingAnswer> Findings);
public sealed record SecurityCoverageAnswer(string Category, [property: System.ComponentModel.DataAnnotations.AllowedValues("checked", "not_applicable", "not_checked")] string Status, string Note);
public sealed record SecurityPointAnswer(string Path, int Line, string Note);
public sealed record SecurityFindingAnswer(string Title, string Summary, [property: System.ComponentModel.DataAnnotations.AllowedValues("critical", "high", "medium", "low")] string Severity,
    string Category, string Cwe, string Path, int Line, int? EndLine, SecurityPointAnswer? Source, SecurityPointAnswer? Sink, List<SecurityPointAnswer> Trace,
    string Attack, string Preconditions, string Fix, [property: System.ComponentModel.DataAnnotations.AllowedValues("high", "medium", "low")] string Confidence, ChangeAnswer? Change)
{
    public SecurityAgentFinding ToFinding() => new(Title.Trim(), Summary.Trim(), Severity, Category, Cwe.Trim(), Path, Line, EndLine,
        Source is { } so ? new SecurityPoint(so.Path, so.Line, so.Note) : null, Sink is { } si ? new SecurityPoint(si.Path, si.Line, si.Note) : null,
        Trace.Select(t => new SecurityPoint(t.Path, t.Line, t.Note)).ToList(), Attack.Trim(), Preconditions.Trim(), Fix.Trim(), Confidence,
        Change is { } c ? new ChangeAnchor(c.Path, c.Line, c.Side, c.Reason) : null);
}
public sealed record RefuterAnswer(List<RefuterVerdictAnswer> Verdicts);
public sealed record RefuterVerdictAnswer(int Index, [property: System.ComponentModel.DataAnnotations.AllowedValues("confirmed", "plausible", "rejected")] string Verdict, string Reason);

/// <summary>The app's rules for security answers: every checklist category once, findings in real files, a CWE, a trace, an impact and a fix.</summary>
public sealed class SecurityAnswerRules
{
    public IReadOnlyDictionary<string, int> Files { get; init; } = new Dictionary<string, int>();
    public Func<string?, int?, ChangeAnchor?, bool>? InScope { get; init; }

    public List<string> Check(SecurityAnswer a)
    {
        var errors = new List<string>();
        var ids = SecurityChecklist.All.Select(c => c.Id).ToHashSet();
        foreach (var g in a.Coverage.GroupBy(c => c.Category))
        {
            if (!ids.Contains(g.Key)) errors.Add($"coverage: \"{g.Key}\" không phải mã mục trong checklist ({string.Join(", ", ids)}).");
            else if (g.Count() > 1) errors.Add($"coverage: {g.Key} xuất hiện {g.Count()} lần, chỉ được một.");
        }
        foreach (var missing in ids.Except(a.Coverage.Select(c => c.Category))) errors.Add($"coverage: thiếu mục {missing} (checked | not_applicable | not_checked).");
        foreach (var c in a.Coverage.Where(c => c.Status != "checked" && string.IsNullOrWhiteSpace(c.Note))) errors.Add($"coverage {c.Category}: {c.Status} cần note giải thích.");
        if (a.Findings.Count > 20) errors.Add($"findings: tối đa 20, đang có {a.Findings.Count}.");
        for (var i = 0; i < a.Findings.Count; i++)
        {
            var f = a.Findings[i];
            var at = $"findings[{i}] \"{(f.Title.Length > 50 ? f.Title[..50] + "…" : f.Title)}\"";
            if (string.IsNullOrWhiteSpace(f.Title) || string.IsNullOrWhiteSpace(f.Summary)) errors.Add($"{at}: title và summary không được trống.");
            else if (f.Title.Length > 160) errors.Add($"{at}: title tối đa 160 ký tự (đang {f.Title.Length}); đưa chi tiết vào summary.");
            if (!ids.Contains(f.Category)) errors.Add($"{at}: category \"{f.Category}\" phải là mã mục trong checklist ({string.Join(", ", ids)}).");
            if (!System.Text.RegularExpressions.Regex.IsMatch(f.Cwe ?? "", @"^CWE-\d+$")) errors.Add($"{at}: cwe phải có dạng CWE-<số>.");
            if (string.IsNullOrWhiteSpace(f.Attack)) errors.Add($"{at}: attack (tác động, ranh giới tin cậy bị ảnh hưởng) không được trống.");
            if (string.IsNullOrWhiteSpace(f.Fix)) errors.Add($"{at}: fix (thay đổi cần làm) không được trống.");
            errors.AddRange(Place(at, f.Path, f.Line, f.EndLine));
            foreach (var (pt, name) in new[] { (f.Source, "source"), (f.Sink, "sink") }) if (pt is not null) errors.AddRange(Place($"{at}.{name}", pt.Path, pt.Line, null));
            for (var k = 0; k < f.Trace.Count; k++) errors.AddRange(Place($"{at}.trace[{k}]", f.Trace[k].Path, f.Trace[k].Line, null));
            if (InScope is not null && !InScope(f.Path, f.Line, f.Change is { } c ? new ChangeAnchor(c.Path, c.Line, c.Side, c.Reason) : null))
                errors.Add($"{at}: không nằm trên dòng PR thêm vào; chỉ báo rủi ro do PR gây ra, và với rủi ro ngoài dòng thêm thì cần change {{path, line, side, reason}}.");
        }
        return errors;
    }

    public static List<string> Check(RefuterAnswer a, int count)
    {
        var errors = new List<string>();
        foreach (var g in a.Verdicts.GroupBy(v => v.Index))
        {
            if (g.Key < 0 || g.Key >= count) errors.Add($"verdicts: index {g.Key} không có (chỉ từ 0 đến {count - 1}).");
            else if (g.Count() > 1) errors.Add($"verdicts: index {g.Key} có {g.Count()} phán quyết, chỉ được một.");
        }
        foreach (var missing in Enumerable.Range(0, count).Except(a.Verdicts.Select(v => v.Index))) errors.Add($"verdicts: thiếu phán quyết cho phát hiện [{missing}].");
        foreach (var v in a.Verdicts.Where(v => string.IsNullOrWhiteSpace(v.Reason))) errors.Add($"verdicts [{v.Index}]: reason không được trống.");
        return errors;
    }

    private IEnumerable<string> Place(string at, string path, int line, int? endLine)
    {
        if (!Files.TryGetValue(path, out var lines)) { yield return $"{at}: path \"{path}\" không có trong code được cung cấp hoặc đã đọc."; yield break; }
        if (line < 1 || (lines > 0 && line > lines)) yield return $"{at}: line {line} nằm ngoài file {path} ({lines} dòng).";
        if (endLine is { } el && (el < line || (lines > 0 && el > lines))) yield return $"{at}: endLine {el} phải từ {line} đến {lines}.";
    }
}

/// <summary>Context handed to the offline responders used in development and tests (never sent to a model).</summary>
public sealed record SecurityFixtureContext(List<ReviewFile> Files);
public sealed record RefuterFixtureContext(List<SecurityAgentFinding> Findings);

public static class SecurityPrompts
{
    public const string Reviewer =
        "You are the security reviewer of this repository. Use static code analysis to identify risks and recommend fixes:\n" +
        "1. Threat model: list the trust boundaries in scope — where untrusted data or code enters (HTTP requests, webhooks, OAuth callbacks, " +
        "files and archives, Git content, code from pull requests that the app runs or previews, AI output, messages, queues) and where it can do harm " +
        "(SQL, shell, file system, HTML/iframes, redirects, outbound requests, secrets, other users' data, background jobs).\n" +
        "2. For EVERY category of the checklist below, check the code in scope and record coverage: checked (you read the relevant code), " +
        "not_applicable (nothing in scope touches it, say why) or not_checked (you could not reach the code, say what is missing). Never skip a category.\n" +
        "3. For each real risk, follow the data from its source to its sink with the tools (read the callers and callees, not only the changed lines) and report it.\n" +
        "Checklist:\n";

    public const string ReviewerOutput =
        "\nReturn JSON {boundaries:[\"...\"], coverage:[{category,status:checked|not_applicable|not_checked,note}], findings:[{title,summary,severity:critical|high|medium|low," +
        "category (checklist id),cwe,path,line,endLine,source:{path,line,note},sink:{path,line,note},trace:[{path,line,note}],attack (potential impact and affected trust boundary, without payloads or reproduction steps)," +
        "preconditions,fix (exact change to make),confidence:high|medium|low,change (when required by the scope)}]}. path:line is the code that must change. Report only risks you can trace in the code; " +
        "say low confidence when a step is assumed. No style issues. Write title, summary, attack and fix in the developer's language (Vietnamese by default).";

    public const string Refuter =
        "You check security findings reported by another reviewer. For each one, try hard to DISPROVE it by reading the code: a check elsewhere " +
        "(middleware, filters, framework defaults, validation, authorization), unreachable code, data that is not attacker-controlled, a wrong path. " +
        "Return JSON {verdicts:[{index,verdict:confirmed|plausible|rejected,reason}]}: confirmed = you followed the trace and it holds; plausible = it may hold " +
        "but a step could not be checked; rejected = you found the code that prevents it (cite path:line). Reasons in the developer's language.";
}

public sealed class SecurityReviewerFixture : IFixtureResponder
{
    public string Role => AgentRole.SecurityReviewer.Name;
    private static readonly Regex Sink = new(@"\b(exec|execSync|spawn)\s*\(", RegexOptions.Compiled);
    private static readonly Regex Source = new(@"\b(req|request)\.(query|body|params)\b", RegexOptions.Compiled);

    public string Respond(ModelRequest r) => Json.Serialize(Review((SecurityFixtureContext)r.Context!));

    /// <summary>Offline stand-in: a value from a request that reaches a command in the same file is command injection.</summary>
    public static SecurityAgentOutput Review(SecurityFixtureContext c)
    {
        var findings = new List<SecurityAgentFinding>();
        foreach (var f in c.Files.Where(f => f.After is not null))
        {
            var lines = f.After!.Split('\n');
            var src = Array.FindIndex(lines, l => Source.IsMatch(l));
            var sink = Array.FindIndex(lines, l => Sink.IsMatch(l));
            if (src < 0 || sink < 0) continue;
            var falsePositive = lines[sink].Contains("prq-test:false-positive", StringComparison.Ordinal);
            findings.Add(new SecurityAgentFinding($"Chèn lệnh hệ điều hành trong {Path.GetFileName(f.Path)}",
                $"Giá trị từ request (dòng {src + 1}) đi thẳng vào lệnh chạy ở dòng {sink + 1}{(falsePositive ? " (false-positive)" : "")}.", "critical", "injection", "CWE-78",
                f.Path, sink + 1, sink + 1, new SecurityPoint(f.Path, src + 1, "giá trị từ request"), new SecurityPoint(f.Path, sink + 1, "chạy lệnh"),
                [new SecurityPoint(f.Path, src + 1, "đọc input"), new SecurityPoint(f.Path, sink + 1, "ghép vào lệnh")],
                "Dữ liệu từ request có thể làm thay đổi lệnh được thực thi trên máy chủ.", "Endpoint nhận request từ người dùng.", "Truyền đối số dạng mảng, không qua shell, và kiểm tra giá trị cho phép.", "high"));
        }
        var coverage = SecurityChecklist.All.Select(cat => new SecurityCoverage(cat.Id, cat.Id == "injection" || findings.Count == 0 ? "checked" : "not_applicable", "fixture")).ToList();
        return new SecurityAgentOutput(c.Files.Count == 0 ? [] : ["HTTP request → handler"], coverage, findings);
    }
}

public sealed class SecurityRefuterFixture : IFixtureResponder
{
    public string Role => AgentRole.SecurityRefuter.Name;
    public string Respond(ModelRequest r) => Json.Serialize(new RefuterOutput(((RefuterFixtureContext)r.Context!).Findings
        .Select((f, i) => f.Summary.Contains("false-positive", StringComparison.Ordinal)
            ? new RefuterVerdict(i, "rejected", "Giá trị đã được kiểm tra trước khi tới lệnh (fixture).")
            : new RefuterVerdict(i, "confirmed", "Lần theo trace thấy dữ liệu từ request tới lệnh không qua kiểm tra (fixture)."))
        .ToList()));
}

/// <summary>The security pass shared by pull-request reviews and repository scans.</summary>
public sealed class SecurityReview(AgentRunner agents)
{
    public sealed record Result(List<(SecurityAgentFinding Finding, SecurityDetail Detail)> Findings, SecurityReport Report, List<Guid> AgentRuns);

    /// <param name="scope">What is in scope, for the report (e.g. "PR #12: 5 files").</param>
    /// <param name="material">The code shown up front (diff, files, listing).</param>
    /// <param name="known">Findings already reported, not to be reported again.</param>
    /// <param name="inScope">Pull requests: whether a finding is in the change (added lines, or a change anchor).</param>
    public async Task<Result> RunAsync(Guid orgId, Guid repoId, string scope, string prefix, string material, List<ReviewFile> files, IEnumerable<string> sources,
        Projects.Code.RepoTools tools, int toolCalls, IReadOnlyCollection<string> known, CancellationToken ct, Func<string?, int?, ChangeAnchor?, bool>? inScope = null)
    {
        var runs = new List<Guid>();
        // Findings and their traces point at code the reviewer was shown or read itself.
        var shown = files.Where(f => f.After is not null).ToDictionary(f => f.Path, f => f.After!.Split('\n').Length);
        var rules = new SecurityAnswerRules { Files = shown, InScope = inScope };
        var answer = await agents.RunStructuredAsync<SecurityAnswer>(orgId, repoId, AgentRole.SecurityReviewer,
            SecurityPrompts.Reviewer + SecurityChecklist.Prompt() + SecurityPrompts.ReviewerOutput + (toolCalls > 0 ? Projects.Code.RepoTools.Hint(toolCalls) : ""),
            $"Scope: {scope}\n\n{material}" + (known.Count == 0 ? "" : "\n\nAlready reported (do not report again):\n" + string.Join("\n", known)),
            new SecurityFixtureContext(files), sources, ct,
            new AgentCallOptions(prefix, toolCalls > 0 ? Projects.Code.RepoTools.Definitions : null, tools.RunAsync, toolCalls)
            {
                Enums = new Dictionary<string, IReadOnlyCollection<string>>
                {
                    ["coverage.category"] = SecurityChecklist.All.Select(c => c.Id).ToList(), ["findings.category"] = SecurityChecklist.All.Select(c => c.Id).ToList(),
                },
            },
            a => { foreach (var read in tools.Reads) shown.TryAdd(read.Split('@')[0].Split(':')[0], 0); return rules.Check(a); });
        runs.AddRange(answer.RunIds);
        var output = new SecurityAgentOutput(answer.Value.Boundaries, answer.Value.Coverage.Select(c => new SecurityCoverage(c.Category, c.Status, c.Note)).ToList(),
            answer.Value.Findings.Select(f => f.ToFinding()).ToList());
        var proposed = (output.Findings ?? []).DistinctBy(f => $"{f.Title}|{f.Path}|{f.Line}").ToList();

        // Every category gets a status: the ones the model did not mention are "not_checked", never silently "fine".
        var coverage = SecurityChecklist.All.Select(cat => (output.Coverage ?? []).First(c => c.Category == cat.Id)).ToList();   // the contract has every category once

        // An adversarial second look: each finding is kept only if the code does not disprove it.
        var verdicts = new Dictionary<int, RefuterVerdict>();
        if (proposed.Count > 0)
        {
            var refute = await agents.RunStructuredAsync<RefuterAnswer>(orgId, repoId, AgentRole.SecurityRefuter,
                SecurityPrompts.Refuter + " Give exactly one verdict for every index listed." + (toolCalls > 0 ? Projects.Code.RepoTools.Hint(Math.Min(toolCalls, AgentRole.SecurityRefuter.MaxToolCalls)) : ""),
                string.Join("\n\n", proposed.Select((f, i) => $"[{i}] {f.Title} ({f.Cwe}) at {f.Path}:{f.Line}\n{f.Summary}\nTrace: {string.Join(" → ", (f.Trace ?? []).Select(t => $"{t.Path}:{t.Line} {t.Note}"))}")),
                new RefuterFixtureContext(proposed), sources, ct,
                new AgentCallOptions(prefix, toolCalls > 0 ? Projects.Code.RepoTools.Definitions : null, tools.RunAsync, Math.Min(toolCalls, AgentRole.SecurityRefuter.MaxToolCalls)),
                a => SecurityAnswerRules.Check(a, proposed.Count));
            runs.AddRange(refute.RunIds);
            foreach (var v in refute.Value.Verdicts) verdicts[v.Index] = new RefuterVerdict(v.Index, v.Verdict, v.Reason);
        }

        var kept = new List<(SecurityAgentFinding, SecurityDetail)>();
        var rejected = new List<SecurityRejected>();
        for (var i = 0; i < proposed.Count; i++)
        {
            var f = proposed[i];
            var v = verdicts.GetValueOrDefault(i);
            if (v?.Verdict == "rejected") { rejected.Add(new SecurityRejected(f.Title, f.Path, f.Line, v.Reason ?? "")); continue; }
            var confidence = v?.Verdict == "confirmed" ? (f.Confidence is "low" ? "medium" : "high") : f.Confidence is "high" or "medium" or "low" ? f.Confidence : "medium";
            if (v?.Verdict == "plausible" && confidence == "high") confidence = "medium";
            var trace = (f.Trace ?? []).Where(t => !string.IsNullOrEmpty(t.Path)).Take(12).ToList();
            kept.Add((f, new SecurityDetail(f.Category, f.Cwe, f.Source, f.Sink, trace, Cut(f.Attack), Cut(f.Preconditions), Cut(f.Fix), confidence,
                v is null ? null : $"{v.Verdict}: {v.Reason}", null)));
        }
        var notCovered = coverage.Where(c => c.Status == "not_checked").Select(c => c.Category).ToList();
        var report = new SecurityReport(scope, (output.Boundaries ?? []).Take(20).ToList(), coverage, [], rejected, 0, 0, tools.Reads.Distinct().Take(200).ToList(), notCovered);
        return new Result(kept, report, runs);
    }

    private static string? Cut(string? s) => s is null ? null : s.Length > 3000 ? s[..3000] : s;

    public static string Severity(string? s) => s is "critical" or "high" or "medium" or "low" or "info" ? s : "medium";
}
