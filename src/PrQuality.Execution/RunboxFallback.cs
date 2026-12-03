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

            var slash = path.LastIndexOf('/');
            var workDir = slash < 0 ? null : path[..slash];
            bool Has(string file) => files.ContainsKey(workDir is null ? file : $"{workDir}/{file}");
            var (install, run, cache) = Has("pnpm-lock.yaml")
                ? ("corepack pnpm install --frozen-lockfile", "corepack pnpm exec", "pnpm-lock.yaml")
                : Has("yarn.lock") ? ("corepack yarn install", "corepack yarn", "yarn.lock")
                : (Has("package-lock.json") ? "npm ci --no-audit --no-fund" : "npm install --no-audit --no-fund",
                    "npx --no-install", Has("package-lock.json") ? "package-lock.json" : "package.json");
            return new RuntimeConfig
            {
                Runtime = "node-22", WorkDir = workDir, InstallCommand = install,
                StartCommand = next ? $"{run} next dev --hostname 127.0.0.1 --port $PORT" : $"{run} vite --host 127.0.0.1 --port $PORT",
                Listen = "tcp", ReadinessPath = "/", ReadinessTimeoutSeconds = 180,
                CacheKeyFiles = [cache], CachePaths = ["node_modules"],
            };
        }
        return null;
    }
}
