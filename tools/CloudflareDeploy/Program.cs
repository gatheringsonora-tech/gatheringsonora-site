using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Blake3;

// CloudflareDeploy: uploads the gatheringsonora.com static site to the
// "gatheringsonora-site" Worker on Cloudflare (Worker with static assets).
//
//   dotnet run --project tools/CloudflareDeploy             dry run (default)
//   dotnet run --project tools/CloudflareDeploy -- --apply   deploy
//   dotnet run --project tools/CloudflareDeploy -- --self-test
//
// Dry run lists the site files and their Cloudflare asset hashes, asks
// Cloudflare which files it already has (this does not deploy anything), and
// says what --apply would upload. Only --apply uploads files and deploys.
//
// The API token is read from CLOUDFLARE_API_TOKEN and is never printed.

return await App.Run(args);

static class App
{
    const string DefaultAccountId = "c383762eb25a982d317192c515d41911";
    const string ScriptName = "gatheringsonora-site";
    const string ApiBase = "https://api.cloudflare.com/client/v4";
    const string CompatibilityDate = "2026-12-01";

    // Same exclude list used for the first Cloudflare deploy on Dec 7, 2026.
    static readonly HashSet<string> ExcludedTopDirs = new(StringComparer.Ordinal) { ".git", "tools", "data", "node_modules" };
    static readonly HashSet<string> ExcludedTopFiles = new(StringComparer.Ordinal) { "CNAME", "README.md", ".gitignore", ".nojekyll" };

    public static async Task<int> Run(string[] args)
    {
        bool apply = args.Contains("--apply");
        bool selfTest = args.Contains("--self-test");
        string? siteDirArg = Option(args, "--site-dir");

        string toolDir = FindToolDir();
        string siteRoot = siteDirArg is not null ? Path.GetFullPath(siteDirArg) : Path.GetFullPath(Path.Combine(toolDir, "..", ".."));
        string workerPath = Path.Combine(toolDir, "worker.js");

        if (selfTest) return SelfTest(siteRoot, workerPath);

        if (!File.Exists(Path.Combine(siteRoot, "index.html")))
        {
            Console.Error.WriteLine($"No index.html in {siteRoot}. Use --site-dir to point at the site repo.");
            return 2;
        }
        if (!File.Exists(workerPath))
        {
            Console.Error.WriteLine($"Missing {workerPath} (the www redirect Worker).");
            return 2;
        }

        var token = Environment.GetEnvironmentVariable("CLOUDFLARE_API_TOKEN");
        token = string.IsNullOrWhiteSpace(token) ? null : token.Trim();
        var accountId = Environment.GetEnvironmentVariable("CLOUDFLARE_ACCOUNT_ID");
        accountId = string.IsNullOrWhiteSpace(accountId) ? DefaultAccountId : accountId.Trim();

        Console.WriteLine(apply ? "Cloudflare deploy: APPLY" : "Cloudflare deploy: dry run (nothing will be uploaded or deployed)");
        Console.WriteLine($"Site folder: {siteRoot}");
        Console.WriteLine($"Worker: {ScriptName}");
        Console.WriteLine($"CLOUDFLARE_API_TOKEN: {(token is null ? "missing" : "set")}");
        Console.WriteLine();

        var files = CollectFiles(siteRoot);
        Console.WriteLine($"Site files ({files.Count}), paths are how Cloudflare serves them:");
        foreach (var f in files)
            Console.WriteLine($"  {f.RemotePath,-45} {f.Hash}  {f.Size,8} bytes");
        Console.WriteLine($"  (left out: .git, tools, data, node_modules, CNAME, README.md, .gitignore, .nojekyll)");
        Console.WriteLine();

        if (token is null)
        {
            Console.WriteLine("No CLOUDFLARE_API_TOKEN, so Cloudflare was not asked which files it already has.");
            if (apply)
            {
                Console.Error.WriteLine("Cannot deploy without CLOUDFLARE_API_TOKEN. Nothing was changed.");
                return 2;
            }
            Console.WriteLine("RESULT: DRY_RUN_LOCAL_ONLY");
            return 0;
        }

        using var cf = new Cloudflare(accountId, token);
        try
        {
            var session = await cf.StartUploadSession(files);
            var need = session.Buckets.SelectMany(b => b).ToHashSet(StringComparer.Ordinal);
            var toUpload = files.Where(f => need.Contains(f.Hash)).ToList();
            var unchanged = files.Where(f => !need.Contains(f.Hash)).ToList();

            Console.WriteLine($"Already on Cloudflare, reused ({unchanged.Count}):");
            foreach (var f in unchanged) Console.WriteLine($"  {f.RemotePath}");
            Console.WriteLine($"New or changed, would upload ({toUpload.Count}):");
            foreach (var f in toUpload) Console.WriteLine($"  {f.RemotePath}");
            Console.WriteLine($"Worker script worker.js ({new FileInfo(workerPath).Length} bytes) is uploaded with every new version.");
            Console.WriteLine();

            if (!apply)
            {
                Console.WriteLine("--apply would: upload the new or changed files above, create a new Worker version with worker.js and all site files, and deploy it to 100%.");
                Console.WriteLine("RESULT: DRY_RUN_OK");
                return 0;
            }

            string completionJwt = session.Jwt;
            if (session.Buckets.Count > 0)
            {
                string? got = null;
                int n = 0;
                foreach (var bucket in session.Buckets)
                {
                    var bucketFiles = bucket.Select(h => files.First(f => f.Hash == h)).ToList();
                    var jwt = await cf.UploadBucket(session.Jwt, bucketFiles);
                    if (!string.IsNullOrEmpty(jwt)) got = jwt;
                    n += bucketFiles.Count;
                    Console.WriteLine($"Uploaded {n} of {toUpload.Count}: {string.Join(", ", bucketFiles.Select(f => f.RemotePath))}");
                }
                if (got is null)
                {
                    Console.Error.WriteLine("Cloudflare did not return an upload completion token. Nothing was deployed.");
                    return 1;
                }
                completionJwt = got;
            }
            else
            {
                Console.WriteLine("No files needed uploading.");
            }

            var gitShort = GitShort(siteRoot);
            var message = $"CloudflareDeploy from site repo {gitShort}";
            var versionId = await cf.UploadVersion(completionJwt, File.ReadAllText(workerPath), message);
            Console.WriteLine($"Created Worker version {versionId}.");
            var deploymentId = await cf.Deploy(versionId, message);
            Console.WriteLine($"Deployed it to 100% (deployment {deploymentId}).");
            Console.WriteLine("RESULT: DEPLOYED");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("ERROR: " + Scrub(ex.Message, token));
            return 1;
        }
    }

    static string? Option(string[] args, string name)
    {
        for (int i = 0; i < args.Length - 1; i++)
            if (args[i] == name) return args[i + 1];
        return null;
    }

    static string FindToolDir()
    {
        // Walk up from the executable until we find worker.js next to the project.
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "CloudflareDeploy.csproj"))) return dir.FullName;
            dir = dir.Parent;
        }
        return Directory.GetCurrentDirectory();
    }

    public static List<SiteFile> CollectFiles(string root)
    {
        var list = new List<SiteFile>();
        foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(root, path).Replace('\\', '/');
            var parts = rel.Split('/');
            if (parts.Length > 1 && ExcludedTopDirs.Contains(parts[0])) continue;
            if (parts.Length == 1 && (ExcludedTopFiles.Contains(parts[0]) || ExcludedTopDirs.Contains(parts[0]))) continue;
            var bytes = File.ReadAllBytes(path);
            list.Add(new SiteFile(path, "/" + rel, AssetHash(bytes, Path.GetExtension(path)), bytes.Length, ContentType(path)));
        }
        return list.OrderBy(f => f.RemotePath, StringComparer.Ordinal).ToList();
    }

    // Same as wrangler: first 32 hex chars of BLAKE3(base64(contents) + extension without the dot).
    public static string AssetHash(byte[] contents, string extension)
    {
        var ext = extension.StartsWith('.') ? extension.Substring(1) : extension;
        using var hasher = Hasher.New();
        hasher.Update(Encoding.ASCII.GetBytes(Convert.ToBase64String(contents)));
        hasher.Update(Encoding.UTF8.GetBytes(ext));
        return Convert.ToHexString(hasher.Finalize().AsSpan()).ToLowerInvariant().Substring(0, 32);
    }

    static string ContentType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".html" or ".htm" => "text/html; charset=utf-8",
        ".css" => "text/css; charset=utf-8",
        ".js" or ".mjs" => "text/javascript; charset=utf-8",
        ".txt" => "text/plain; charset=utf-8",
        ".xml" => "application/xml",
        ".json" => "application/json",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".png" => "image/png",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        ".svg" => "image/svg+xml",
        ".ico" => "image/x-icon",
        ".pdf" => "application/pdf",
        ".woff" => "font/woff",
        ".woff2" => "font/woff2",
        _ => "application/octet-stream",
    };

    static string GitShort(string dir)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo("git", "rev-parse --short HEAD") { WorkingDirectory = dir, RedirectStandardOutput = true, RedirectStandardError = true };
            using var p = System.Diagnostics.Process.Start(psi)!;
            var o = p.StandardOutput.ReadToEnd().Trim();
            p.WaitForExit();
            return p.ExitCode == 0 && o.Length > 0 ? o : "(unknown commit)";
        }
        catch { return "(unknown commit)"; }
    }

    static string Scrub(string s, string? token) => string.IsNullOrEmpty(token) ? s : s.Replace(token, "[token]");

    static int SelfTest(string siteRoot, string workerPath)
    {
        int fails = 0;
        void Check(bool ok, string what) { Console.WriteLine((ok ? "ok   " : "FAIL ") + what); if (!ok) fails++; }

        // Known value: BLAKE3(base64("Minimal assets upload reproduction.\n") + "html"), first 32 hex.
        var known = AssetHash(Encoding.UTF8.GetBytes("Minimal assets upload reproduction.\n"), ".html");
        Check(known == "3ddf77e214be1a9bf64653f36e7abbee", $"known BLAKE3 asset hash ({known})");

        var files = CollectFiles(siteRoot);
        Check(files.Any(f => f.RemotePath == "/index.html"), "index.html included");
        Check(files.Any(f => f.RemotePath == "/privacy-policy/index.html"), "privacy-policy/index.html included");
        Check(!files.Any(f => f.RemotePath.StartsWith("/tools/")), "tools/ left out");
        Check(!files.Any(f => f.RemotePath.StartsWith("/data/")), "data/ left out");
        Check(!files.Any(f => f.RemotePath.StartsWith("/.git/")), ".git left out");
        Check(!files.Any(f => f.RemotePath is "/CNAME" or "/README.md" or "/.gitignore" or "/.nojekyll"), "CNAME, README.md, .gitignore, .nojekyll left out");
        Check(File.Exists(workerPath) && File.ReadAllText(workerPath).Contains("www.gatheringsonora.com"), "worker.js present with the www redirect");
        Console.WriteLine(fails == 0 ? "RESULT: SELF_TEST_OK" : $"RESULT: SELF_TEST_FAILED {fails}");
        return fails == 0 ? 0 : 1;
    }
}

record SiteFile(string LocalPath, string RemotePath, string Hash, long Size, string ContentType);

record UploadSession(string Jwt, List<List<string>> Buckets);

sealed class Cloudflare : IDisposable
{
    readonly HttpClient http = new();
    readonly string accountId;
    readonly string token;

    public Cloudflare(string accountId, string token)
    {
        this.accountId = accountId;
        this.token = token;
    }

    public void Dispose() => http.Dispose();

    static JsonNode Parse(string body, string what, HttpStatusCode status)
    {
        JsonNode? node;
        try { node = JsonNode.Parse(body); }
        catch { throw new InvalidOperationException($"{what}: HTTP {(int)status}, response was not JSON."); }
        if (node is null) throw new InvalidOperationException($"{what}: empty response.");
        if (node["success"]?.GetValue<bool>() != true)
        {
            var errs = node["errors"]?.ToJsonString() ?? "";
            throw new InvalidOperationException($"{what}: HTTP {(int)status} {errs}");
        }
        return node;
    }

    HttpRequestMessage Req(HttpMethod m, string path)
    {
        var r = new HttpRequestMessage(m, "https://api.cloudflare.com/client/v4" + path);
        r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return r;
    }

    public async Task<UploadSession> StartUploadSession(List<SiteFile> files)
    {
        var manifest = new JsonObject();
        foreach (var f in files)
            manifest[f.RemotePath] = new JsonObject { ["hash"] = f.Hash, ["size"] = f.Size };
        var req = Req(HttpMethod.Post, $"/accounts/{accountId}/workers/scripts/gatheringsonora-site/assets-upload-session");
        req.Content = new StringContent(new JsonObject { ["manifest"] = manifest }.ToJsonString(), Encoding.UTF8, "application/json");
        using var resp = await http.SendAsync(req);
        var node = Parse(await resp.Content.ReadAsStringAsync(), "Start asset upload session", resp.StatusCode);
        var result = node["result"]!;
        var jwt = result["jwt"]?.GetValue<string>() ?? "";
        var buckets = new List<List<string>>();
        foreach (var b in result["buckets"]?.AsArray() ?? new JsonArray())
            buckets.Add(b!.AsArray().Select(x => x!.GetValue<string>()).ToList());
        return new UploadSession(jwt, buckets);
    }

    public async Task<string?> UploadBucket(string uploadJwt, List<SiteFile> bucket)
    {
        var form = new MultipartFormDataContent();
        foreach (var f in bucket)
        {
            var b64 = Convert.ToBase64String(File.ReadAllBytes(f.LocalPath));
            var part = new StringContent(b64, Encoding.ASCII);
            part.Headers.ContentType = MediaTypeHeaderValue.Parse(f.ContentType);
            form.Add(part, f.Hash, f.Hash);
        }
        var req = new HttpRequestMessage(HttpMethod.Post, $"https://api.cloudflare.com/client/v4/accounts/{accountId}/workers/assets/upload?base64=true");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", uploadJwt);
        req.Content = form;
        using var resp = await http.SendAsync(req);
        var node = Parse(await resp.Content.ReadAsStringAsync(), "Upload assets", resp.StatusCode);
        return node["result"]?["jwt"]?.GetValue<string>();
    }

    public async Task<string> UploadVersion(string completionJwt, string workerSource, string message)
    {
        var metadata = new JsonObject
        {
            ["main_module"] = "worker.js",
            ["compatibility_date"] = "2026-12-01",
            ["assets"] = new JsonObject
            {
                ["jwt"] = completionJwt,
                ["config"] = new JsonObject
                {
                    ["html_handling"] = "auto-trailing-slash",
                    ["not_found_handling"] = "none",
                    ["run_worker_first"] = true,
                },
            },
            ["bindings"] = new JsonArray { new JsonObject { ["type"] = "assets", ["name"] = "ASSETS" } },
            ["annotations"] = new JsonObject { ["workers/message"] = message },
        };
        var form = new MultipartFormDataContent();
        form.Add(new StringContent(metadata.ToJsonString(), Encoding.UTF8, "application/json"), "metadata");
        var worker = new ByteArrayContent(Encoding.UTF8.GetBytes(workerSource));
        worker.Headers.ContentType = new MediaTypeHeaderValue("application/javascript+module");
        form.Add(worker, "worker.js", "worker.js");
        var req = Req(HttpMethod.Post, $"/accounts/{accountId}/workers/scripts/gatheringsonora-site/versions");
        req.Content = form;
        using var resp = await http.SendAsync(req);
        var node = Parse(await resp.Content.ReadAsStringAsync(), "Upload Worker version", resp.StatusCode);
        return node["result"]?["id"]?.GetValue<string>() ?? throw new InvalidOperationException("Upload Worker version: no version id.");
    }

    public async Task<string> Deploy(string versionId, string message)
    {
        var body = new JsonObject
        {
            ["strategy"] = "percentage",
            ["versions"] = new JsonArray { new JsonObject { ["version_id"] = versionId, ["percentage"] = 100 } },
            ["annotations"] = new JsonObject { ["workers/message"] = message },
        };
        var req = Req(HttpMethod.Post, $"/accounts/{accountId}/workers/scripts/gatheringsonora-site/deployments");
        req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var resp = await http.SendAsync(req);
        var node = Parse(await resp.Content.ReadAsStringAsync(), "Deploy Worker version", resp.StatusCode);
        return node["result"]?["id"]?.GetValue<string>() ?? "(no id)";
    }
}
