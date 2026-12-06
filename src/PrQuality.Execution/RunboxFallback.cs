using System.Text.Json.Nodes;

namespace PrQuality.Execution;

internal static class RunboxFallback
{
    public static RuntimeConfig? Detect(IReadOnlyDictionary<string, string> files)
    {
        foreach (var (path, text) in files.Where(f => f.Key == "package.json" || f.Key.EndsWith("/package.json"))
                     .OrderBy(f => f.Key.Count(c => c == '/')).ThenBy(f => f.Key))
        {
            JsonObject? manifest;
            try { manifest = JsonNode.Parse(text) as JsonObject; }
            catch (System.Text.Json.JsonException) { continue; }
            if (manifest is null) continue;
            bool Dependency(string name) => ((manifest["dependencies"] as JsonObject)?.ContainsKey(name) ?? false) ||
                ((manifest["devDependencies"] as JsonObject)?.ContainsKey(name) ?? false);
            var next = Dependency("next");
            if (!next && !Dependency("vite")) continue;

            var appDir = Parent(path);
            var workDir = WorkspaceRoot(files, appDir);
            bool Has(string file) => files.ContainsKey(In(workDir, file));
            var (install, run, cache) = Has("pnpm-lock.yaml")
                ? ("corepack pnpm install --frozen-lockfile", "corepack pnpm exec", "pnpm-lock.yaml")
                : Has("yarn.lock") ? ("corepack yarn install", "corepack yarn exec", "yarn.lock")
                : (Has("package-lock.json") ? "npm ci --no-audit --no-fund" : "npm install --no-audit --no-fund",
                    "npx --no-install", Has("package-lock.json") ? "package-lock.json" : "package.json");
            var relativeAppDir = workDir == appDir ? null : workDir is null ? appDir : appDir![(workDir.Length + 1)..];
            var prefix = relativeAppDir is null ? "" : $"cd -- '{relativeAppDir.Replace("'", "'\"'\"'")}' && ";
            return new RuntimeConfig
            {
                Runtime = "node-22", WorkDir = workDir, InstallCommand = install,
                StartCommand = prefix + (next ? $"{run} next dev --hostname 127.0.0.1 --port $PORT" : $"{run} vite --host 127.0.0.1 --port $PORT"),
                Listen = "tcp", ReadinessPath = "/", ReadinessTimeoutSeconds = 180,
                CacheKeyFiles = [cache], CachePaths = ["node_modules"],
            };
        }
        return null;
    }

    private static string? WorkspaceRoot(IReadOnlyDictionary<string, string> files, string? appDir)
    {
        for (var dir = appDir; dir is not null;)
        {
            // A package with its own lockfile can be installed by itself.
            if (files.ContainsKey(In(dir, "package-lock.json")) || files.ContainsKey(In(dir, "pnpm-lock.yaml")) ||
                files.ContainsKey(In(dir, "yarn.lock"))) return dir;
            dir = Parent(dir);
            if (files.ContainsKey(In(dir, "pnpm-workspace.yaml"))) return dir;
            if (!files.TryGetValue(In(dir, "package.json"), out var text)) continue;
            try
            {
                if (JsonNode.Parse(text) is JsonObject manifest && manifest["workspaces"] is JsonArray or JsonObject) return dir;
            }
            catch (System.Text.Json.JsonException) { /* Keep looking for a usable workspace manifest. */ }
        }
        return appDir;
    }

    private static string In(string? dir, string file) => dir is null ? file : $"{dir}/{file}";

    private static string? Parent(string path) => path.LastIndexOf('/') is var slash && slash >= 0 ? path[..slash] : null;
}
