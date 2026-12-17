#:property TargetFramework=net10.0
#:property PublishAot=false

using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

return await Release.RunAsync(args);

static class Release
{
    private const string Compose = "docker compose --env-file .env -f deploy/docker-compose.yaml";
    private static readonly string[] SshOptions =
        ["-o", "BatchMode=yes", "-o", "StrictHostKeyChecking=accept-new", "-o", "ConnectTimeout=10"];
    private static readonly HashSet<string> ExcludedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin", "obj", "node_modules", "dist", "tests", "docs", ".git", ".vs", ".vscode",
        ".workbuddy", ".npm-cache", ".codex", ".agents", ".aws", ".aspire", "artifacts", "AppData", "TestResults"
    };

    public static async Task<int> RunAsync(string[] args)
    {
        if (args.Any(a => a is "--help" or "-h"))
        {
            PrintHelp();
            return 0;
        }

        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancellation.Cancel(); };
        try
        {
            var options = Options.Parse(args, SourcePath());
            Validate(options);
            Console.WriteLine($"SmartKB release: {(options.Target.Length == 0 ? "api + web" : options.Target)}");
            Console.WriteLine($"Source:  {options.ProjectRoot}");
            Console.WriteLine($"Package: {options.PackagePath}");
            Console.WriteLine($"Host:    {options.Host}");

            if (options.DryRun)
            {
                PrintPlan(options);
                return 0;
            }

            if (options.PackageOnly)
            {
                CreatePackage(options, cancellation.Token);
                return 0;
            }

            Console.WriteLine("[1/6] Building solution (Release)...");
            await CommandAsync("dotnet",
                ["build", Path.Combine(options.ProjectRoot, "SmartKB.slnx"), "-c", "Release", "--nologo", "-v", "minimal"],
                options.ProjectRoot, cancellation.Token);

            Console.WriteLine("[2/6] Creating source package...");
            CreatePackage(options, cancellation.Token);

            Console.WriteLine("[3/6] Uploading package...");
            await CommandAsync("scp", [.. SshOptions, options.PackagePath, options.Host + ":~/SmartKB-deploy.tar.gz"],
                options.ProjectRoot, cancellation.Token);

            Console.WriteLine("[4/6] Backing up remote root .env and database...");
            await RemoteAsync(options,
                "set -eu; test -f ~/smartkb/.env; cp ~/smartkb/.env ~/smartkb.env.bak; chmod 600 ~/smartkb.env.bak; echo ENV_BACKUP_OK",
                cancellation.Token);
            if (!options.SkipDatabaseBackup)
                await RemoteAsync(options, """
                    set -eu
                    backup=~/smartkb-predeploy-$(date +%Y%m%d_%H%M%S).dump
                    docker exec smartkb-db sh -c 'pg_dump -U "$POSTGRES_USER" -d "$POSTGRES_DB" -Fc' > "$backup"
                    test -s "$backup"
                    chmod 600 "$backup"
                    echo DB_BACKUP_OK
                    """, cancellation.Token);

            Console.WriteLine("[5/6] Replacing sources, validating Compose and rebuilding...");
            await RemoteAsync(options, """
                set -eu
                test -f ~/smartkb.env.bak
                rm -rf ~/smartkb
                mkdir -p ~/smartkb
                tar -xzf ~/SmartKB-deploy.tar.gz -C ~/smartkb
                cp ~/smartkb.env.bak ~/smartkb/.env
                chmod 600 ~/smartkb/.env
                rm ~/smartkb.env.bak
                echo UNPACK_OK
                """, cancellation.Token);
            await RemoteAsync(options, $"cd ~/smartkb && {Compose} config --quiet", cancellation.Token);
            await RemoteAsync(options, $"cd ~/smartkb && {DeployCommand(options.Target)}".TrimEnd(),
                cancellation.Token);

            Console.WriteLine("[6/6] Verifying services...");
            await RemoteAsync(options, $"cd ~/smartkb && {Compose} ps", cancellation.Token);
            // /health 不能用状态码判定：SPA 回退同样返回 200，所以要校验响应体是 API 的 JSON。
            // /api/kbs 未带令牌必须是 401；/v1/models 网关开启是 401、关闭是 503，
            // 拿到 200 说明请求被 SPA 回退成 index.html，即 nginx 少了 /v1/ 反代。
            await RemoteAsync(options, """
                set -eu
                attempt=0
                while [ "$attempt" -lt 30 ]; do
                  body=$(curl -s http://localhost/health || true)
                  api=$(curl -s -o /dev/null -w '%{http_code}' http://localhost/api/kbs || true)
                  v1=$(curl -s -o /dev/null -w '%{http_code}' http://localhost/v1/models || true)
                  case "$body" in *'"checks"'*) health_ok=1 ;; *) health_ok=0 ;; esac
                  case "$v1" in 401|503) v1_ok=1 ;; *) v1_ok=0 ;; esac
                  if [ "$health_ok" = 1 ] && [ "$api" = 401 ] && [ "$v1_ok" = 1 ]; then
                    printf 'health: json ok\napi: %s\nv1: %s\n' "$api" "$v1"
                    exit 0
                  fi
                  attempt=$((attempt + 1))
                  sleep 2
                done
                printf 'Verification failed: health_json=%s api=%s v1=%s\n' \
                  "$health_ok" "$api" "$v1" >&2
                exit 1
                """, cancellation.Token);
            Console.WriteLine("[OK] Release finished.");
            return 0;
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("[CANCELLED] Release stopped.");
            return 130;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[FAILED] {ex.Message}");
            Console.Error.WriteLine("After remote backup, the environment recovery file is ~/smartkb.env.bak.");
            return 1;
        }
    }

    private static string SourcePath([CallerFilePath] string path = "") => path;

    private static void Validate(Options options)
    {
        foreach (var relative in new[]
        {
            "SmartKB.slnx", "Directory.Build.props", "Directory.Packages.props", "NuGet.Config",
            "deploy/docker-compose.yaml", "deploy/.env.example",
            "src/SmartKB.Api/Dockerfile", "src/SmartKB.Migrations/Dockerfile", "web/Dockerfile"
        })
            if (!File.Exists(Path.Combine(options.ProjectRoot, relative)))
                throw new ArgumentException($"Required source file not found: {Path.Combine(options.ProjectRoot, relative)}");

        if (!options.PackagePath.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Package path must end with .tar.gz.");
        if (!Regex.IsMatch(options.Host, @"\A(?:[A-Za-z0-9_][A-Za-z0-9._-]*@)?[A-Za-z0-9][A-Za-z0-9._-]*\z"))
            throw new ArgumentException("Host must be a hostname or IPv4 address, optionally prefixed with user@.");
    }

    private static string DeployCommand(string target) => target switch
    {
        "web" => $"{Compose} up -d --build --no-deps web",
        "api" => $"{Compose} up -d --build migrations api",
        _ => $"{Compose} up -d --build"
    };

    private static void PrintPlan(Options options)
    {
        Console.WriteLine("[DRYRUN] No source build, archive, upload, or remote command is executed.");
        if (!options.PackageOnly)
            Console.WriteLine($"[DRYRUN] dotnet build \"{Path.Combine(options.ProjectRoot, "SmartKB.slnx")}\" -c Release");
        Console.WriteLine($"[DRYRUN] Package filtered sources into \"{options.PackagePath}\" (exclude actual .env).");
        if (options.PackageOnly) return;
        Console.WriteLine($"[DRYRUN] scp package to {options.Host}:~/SmartKB-deploy.tar.gz");
        Console.WriteLine("[DRYRUN] Back up ~/smartkb/.env; restore it at the repository root after unpacking.");
        Console.WriteLine(options.SkipDatabaseBackup
            ? "[DRYRUN] Database backup explicitly skipped."
            : "[DRYRUN] Back up PostgreSQL using the container's POSTGRES_USER and POSTGRES_DB.");
        Console.WriteLine($"[DRYRUN] Remote: cd ~/smartkb && {Compose} config --quiet");
        Console.WriteLine($"[DRYRUN] Remote: cd ~/smartkb && {DeployCommand(options.Target)}".TrimEnd());
        Console.WriteLine($"[DRYRUN] Remote: cd ~/smartkb && {Compose} ps");
        Console.WriteLine("[DRYRUN] Verify HTTP /health returns API JSON, /api/kbs=401, /v1/models=401|503.");
    }

    private static void CreatePackage(Options options, CancellationToken ct)
    {
        var temporaryRoot = Path.GetFullPath(Path.GetTempPath());
        var stage = Path.Combine(temporaryRoot, "smartkb-release-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        try
        {
            CopySources(options.ProjectRoot, stage, stage, ct);
            Directory.CreateDirectory(Path.GetDirectoryName(options.PackagePath)!);
            using (var output = File.Create(options.PackagePath))
            using (var gzip = new GZipStream(output, CompressionLevel.Optimal))
                TarFile.CreateFromDirectory(stage, gzip, includeBaseDirectory: false);
            Console.WriteLine($"[OK] Package created: {options.PackagePath}");
        }
        finally
        {
            // Delete only the uniquely created staging directory directly under the temporary root.
            var resolved = Path.GetFullPath(stage);
            if (Path.GetDirectoryName(resolved) != Path.TrimEndingDirectorySeparator(temporaryRoot) ||
                !Regex.IsMatch(Path.GetFileName(resolved), @"\Asmartkb-release-[a-f0-9]{32}\z"))
                throw new InvalidOperationException("Refusing to clean an unexpected staging directory.");
            Directory.Delete(resolved, recursive: true);
        }
    }

    private static void CopySources(string source, string destination, string stage, CancellationToken ct)
    {
        foreach (var entry in new DirectoryInfo(source).EnumerateFileSystemInfos())
        {
            ct.ThrowIfCancellationRequested();
            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) continue;
            if (entry is DirectoryInfo directory)
            {
                if (ExcludedDirectories.Contains(entry.Name) || Path.GetFullPath(entry.FullName) == stage) continue;
                var target = Path.Combine(destination, entry.Name);
                Directory.CreateDirectory(target);
                CopySources(directory.FullName, target, stage, ct);
            }
            else
            {
                var name = entry.Name;
                if (name.Equals(".env", StringComparison.OrdinalIgnoreCase) ||
                    (name.StartsWith(".env.", StringComparison.OrdinalIgnoreCase) &&
                     !name.Equals(".env.example", StringComparison.OrdinalIgnoreCase)) ||
                    new[] { ".user", ".suo", ".bat", ".tar.gz", ".dump", ".log", ".tmp", ".md" }
                        .Any(suffix => name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)))
                    continue;
                File.Copy(entry.FullName, Path.Combine(destination, name));
            }
        }
    }

    private static Task RemoteAsync(Options options, string command, CancellationToken ct) =>
        CommandAsync("ssh", [.. SshOptions, options.Host, command.ReplaceLineEndings("\n")], options.ProjectRoot, ct);

    private static async Task CommandAsync(string executable, string[] arguments, string directory, CancellationToken ct)
    {
        var start = new ProcessStartInfo(executable) { WorkingDirectory = directory, UseShellExecute = false };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"Cannot start {executable}.");
        try { await process.WaitForExitAsync(ct); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            throw;
        }
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"{executable} failed with exit code {process.ExitCode}.");
    }

    private static void PrintHelp() => Console.WriteLine("""
        SmartKB release (.NET 10 SDK+, single-file C#)
        Usage: dotnet run --file deploy/publish.cs -- [all|api|web] [options]

          --dry-run              Print the release plan only; no upload or remote operations.
          --package-only         Create the source archive only; no build, upload or remote operations.
          --skip-db-backup       Skip the remote PostgreSQL backup.
          --project-root PATH   Override source root (default: parent of this script's directory).
          --package PATH        Override output .tar.gz (default: temporary directory).
          --host USER@HOST      Override SSH target.
          --help                Print this help.

        Environment: SMARTKB_PROJECT, SMARTKB_PKG, SMARTKB_HOST, DRYRUN=1, SKIP_DB_BACKUP=1.
        Root .env stays outside the archive; deploy/.env.example is included. No pause is required.
        """);

    private sealed class Options
    {
        public string Target { get; private set; } = "";
        public string ProjectRoot { get; private set; } = "";
        public string PackagePath { get; private set; } = "";
        public string Host { get; private set; } = "";
        public bool DryRun { get; private set; }
        public bool PackageOnly { get; private set; }
        public bool SkipDatabaseBackup { get; private set; }

        public static Options Parse(string[] args, string sourcePath)
        {
            static string? Env(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : null;
            static bool Flag(string name) => Env(name) is { } value &&
                (value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase));
            var options = new Options
            {
                ProjectRoot = Env("SMARTKB_PROJECT") ?? Path.GetDirectoryName(Path.GetDirectoryName(sourcePath))!,
                PackagePath = Env("SMARTKB_PKG") ?? Path.Combine(Path.GetTempPath(), "SmartKB-deploy.tar.gz"),
                Host = Env("SMARTKB_HOST") ?? "lee@192.168.245.128",
                DryRun = Flag("DRYRUN"),
                SkipDatabaseBackup = Flag("SKIP_DB_BACKUP")
            };
            var hasTarget = false;
            for (var i = 0; i < args.Length; i++)
            {
                string Value() => ++i < args.Length ? args[i] : throw new ArgumentException($"Missing value for {args[i - 1]}.");
                switch (args[i].ToLowerInvariant())
                {
                    case "--dry-run": options.DryRun = true; break;
                    case "--package-only": options.PackageOnly = true; break;
                    case "--skip-db-backup": options.SkipDatabaseBackup = true; break;
                    case "--project-root": options.ProjectRoot = Value(); break;
                    case "--package": options.PackagePath = Value(); break;
                    case "--host": options.Host = Value(); break;
                    case "all" or "api" or "web" when !hasTarget:
                        options.Target = args[i].Equals("all", StringComparison.OrdinalIgnoreCase) ? "" : args[i].ToLowerInvariant();
                        hasTarget = true;
                        break;
                    default: throw new ArgumentException($"Unknown argument: {args[i]}. Use --help.");
                }
            }
            options.ProjectRoot = Path.GetFullPath(options.ProjectRoot);
            options.PackagePath = Path.GetFullPath(options.PackagePath);
            return options;
        }
    }
}
