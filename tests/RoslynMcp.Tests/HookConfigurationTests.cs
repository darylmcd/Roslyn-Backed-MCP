using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using RoslynMcp.Host.Stdio.Catalog;

namespace RoslynMcp.Tests;

[TestClass]
public sealed class HookConfigurationTests
{
    private const string BareRoslynPrefix = "mcp__roslyn__";
    private const string PluginRoslynPrefix = "mcp__plugin_roslyn-mcp_roslyn__";

    // ----- Shipped hooks/hooks.json (plugin-distributed; consumer-facing) -----

    [TestMethod]
    public void Shipped_PreToolUse_DoesNotContain_RoslynApplyTranscriptGate()
    {
        using var document = LoadShippedHooks();
        var preToolUseHooks = GetHookEntries(document, "PreToolUse");

        var transcriptApplyGate = preToolUseHooks.FirstOrDefault(entry =>
            GetMatcher(entry).StartsWith("mcp__roslyn__", StringComparison.Ordinal) &&
            GetMatcher(entry).Contains("_apply", StringComparison.Ordinal) &&
            GetPromptTexts(entry).Any(prompt =>
                prompt.Contains("recent conversation", StringComparison.OrdinalIgnoreCase) ||
                prompt.Contains("valid preview evidence", StringComparison.OrdinalIgnoreCase)));

        Assert.AreEqual(JsonValueKind.Undefined, transcriptApplyGate.ValueKind,
            "Roslyn apply tools must rely on previewToken/tool-level validation, not transcript-scanning PreToolUse prompts.");
    }

    [TestMethod]
    public void Shipped_PostToolUse_KeepsRoslynApplyVerificationReminder()
    {
        using var document = LoadShippedHooks();
        var applyEntry = FindEntryByMatcher(GetHookEntries(document, "PostToolUse"), "rename_apply");

        var reminder = GetCommands(applyEntry).SingleOrDefault();
        Assert.IsNotNull(reminder, "The post-apply verification reminder must remain as a command hook.");
        StringAssert.Contains(reminder, "compile_check",
            "The post-apply reminder must name compile_check.");
    }

    [TestMethod]
    public void Shipped_PostToolUse_RoslynMatchersCoverBareAndPluginPrefixes()
    {
        using var document = LoadShippedHooks();
        var postToolUseHooks = GetHookEntries(document, "PostToolUse");

        var serverInfoMatcher = GetMatcher(FindEntryByMatcher(postToolUseHooks, "server_info"));
        var applyMatcher = GetMatcher(FindEntryByMatcher(postToolUseHooks, "rename_apply"));

        AssertMatcherCoversRoslynPrefixes(serverInfoMatcher, "server_info");
        var catalogNames = ServerSurfaceCatalog.Tools
            .Select(entry => entry.Name)
            .Order(StringComparer.Ordinal)
            .ToArray();
        var expected = catalogNames
            .Where(name => name.EndsWith("_apply", StringComparison.Ordinal) || name == "apply_composite")
            .ToArray();
        var mismatches = new List<string>();
        foreach (var prefix in new[] { BareRoslynPrefix, PluginRoslynPrefix })
        {
            var actual = catalogNames.Where(name => Regex.IsMatch(prefix + name, applyMatcher)).ToArray();
            var missing = expected.Except(actual, StringComparer.Ordinal).ToArray();
            var unexpected = actual.Except(expected, StringComparer.Ordinal).ToArray();
            if (missing.Length > 0 || unexpected.Length > 0)
            {
                mismatches.Add($"{prefix}: missing ({missing.Length}) [{string.Join(", ", missing)}]; " +
                    $"unexpected ({unexpected.Length}) [{string.Join(", ", unexpected)}]");
            }
        }

        Assert.IsEmpty(mismatches, string.Join(Environment.NewLine, mismatches));
        Assert.IsFalse(Regex.IsMatch("mcp__other__rename_apply", applyMatcher));

        foreach (var prefix in new[] { BareRoslynPrefix, PluginRoslynPrefix })
        {
            foreach (var nearMiss in new[] { $"{prefix}rename_apply_preview", $"{prefix}unknown_apply", $"extra_{prefix}rename_apply" })
            {
                Assert.IsFalse(Regex.IsMatch(nearMiss, applyMatcher), $"Apply matcher must reject '{nearMiss}'.");
            }
        }
    }

    [TestMethod]
    public void Shipped_PostToolUse_PromptHooks_CannotEndTheTurn()
    {
        // A PostToolUse prompt hook whose evaluator answers anything but {"ok":true} blocks, and a
        // block ends the agent turn unless continueOnBlock feeds the reason back instead
        // (plugin-post-apply-hook-halts-agent).
        using var document = LoadShippedHooks();
        var promptHooks = new List<(string Matcher, JsonElement Hook)>();
        foreach (var entry in GetHookEntries(document, "PostToolUse"))
        {
            foreach (var hook in entry.GetProperty("hooks").EnumerateArray())
            {
                if (hook.TryGetProperty("type", out var type) && type.GetString() == "prompt")
                {
                    promptHooks.Add((GetMatcher(entry), hook));
                }
            }
        }

        Assert.IsNotEmpty(promptHooks, "The server_info update-notice prompt hook must remain.");
        foreach (var (matcher, hook) in promptHooks)
        {
            Assert.IsTrue(
                hook.TryGetProperty("continueOnBlock", out var flag) && flag.ValueKind == JsonValueKind.True,
                $"PostToolUse prompt hook (matcher='{matcher}') must set continueOnBlock:true, otherwise a non-ok evaluator reply ends the agent turn.");
        }
    }

    [TestMethod]
    public async Task Shipped_ApplyReminder_IsNonBlockingCommandHook()
    {
        using var document = LoadShippedHooks();
        var applyEntry = FindEntryByMatcher(GetHookEntries(document, "PostToolUse"), "rename_apply");

        var hooks = applyEntry.GetProperty("hooks").EnumerateArray().ToList();
        Assert.HasCount(1, hooks);
        Assert.AreEqual("command", hooks[0].GetProperty("type").GetString(),
            "The apply reminder must be a command hook: a prompt hook's non-ok reply ends the agent turn.");
        var command = hooks[0].GetProperty("command").GetString() ?? string.Empty;

        var result = await RunHookCommandAsync(command);
        Assert.AreEqual(0, result.ExitCode, $"Hook command must exit 0. stderr={result.StdErr}");

        using var output = JsonDocument.Parse(result.StdOut.Trim('\r', '\n'));
        var root = output.RootElement;
        Assert.AreEqual(JsonValueKind.Object, root.ValueKind);
        foreach (var forbidden in new[] { "continue", "decision", "stopReason" })
        {
            Assert.IsFalse(root.TryGetProperty(forbidden, out _), $"Hook output must not set '{forbidden}' (it ends or blocks the turn).");
        }

        var specific = root.GetProperty("hookSpecificOutput");
        Assert.AreEqual("PostToolUse", specific.GetProperty("hookEventName").GetString());
        StringAssert.Contains(specific.GetProperty("additionalContext").GetString(), "compile_check");
    }

    [TestMethod]
    public void Shipped_ServerInfoPrompt_ReadsCheckStatusForUnknownAvailability()
    {
        // Unknown availability must be explicit: false means "no newer release" only after
        // a succeeded check, while null means the result is unknown and requires checkStatus.
        using var document = LoadShippedHooks();
        var prompt = GetPromptTexts(FindEntryByMatcher(GetHookEntries(document, "PostToolUse"), "server_info")).Single();

        foreach (var required in new[] { "update.checkStatus", "'succeeded'", "pending", "neverChecked", "failed", "timedOut" })
        {
            StringAssert.Contains(prompt, required, $"server_info prompt must name '{required}'");
        }
        StringAssert.Contains(prompt, "null", "server_info prompt must name null availability explicitly.");
        StringAssert.Contains(prompt, "null means availability is unknown",
            "server_info prompt must not interpret null as no newer release.");
    }

    [TestMethod]
    public void Shipped_HooksJson_CommandHooksAreRepoIndependent()
    {
        // Regression guard for `roslyn-mcp-edit-hooks-mis-scoped-cross-repo` (2026-05-21).
        //
        // Shipped command hooks run in every consumer repo, so they must not reference
        // repo-local paths: ${CLAUDE_PROJECT_DIR}/eng/*.ps1 produced pwsh exit-64 failures on
        // every matching tool call (BioRemote cross-repo retrospective §F1: 8,398 silent
        // failures across 88 sessions in 11 repos over 14 days). Self-contained commands
        // (a single-quoted echo) are fine. Maintainer-only hooks belong in .claude/settings.json.
        using var document = LoadShippedHooks();
        foreach (var phase in new[] { "PreToolUse", "PostToolUse" })
        {
            foreach (var entry in GetHookEntries(document, phase))
            {
                foreach (var command in GetCommands(entry))
                {
                    foreach (var banned in new[] { "CLAUDE_PROJECT_DIR", "eng/", "eng\\", ".ps1" })
                    {
                        Assert.IsFalse(command.Contains(banned, StringComparison.OrdinalIgnoreCase),
                            $"Shipped hooks/hooks.json command hook in {phase} (matcher='{GetMatcher(entry)}', command='{command}') references repo-local '{banned}'. " +
                            "Move maintainer command-based hooks to .claude/settings.json (loaded only when CWD is this repo).");
                    }
                }
            }
        }
    }

    // ----- Repo-local .claude/settings.json (maintainer-only; not shipped) -----

    [TestMethod]
    public void LocalSettings_PreToolUse_KeepsReleaseManagedFileGuard()
    {
        using var document = LoadLocalSettings();
        var preToolUseHooks = GetHookEntries(document, "PreToolUse");

        var releaseGuard = preToolUseHooks.SingleOrDefault(entry =>
            GetMatcher(entry) == "Edit|Write|MultiEdit" &&
            GetCommands(entry).Any(command =>
                command.Contains("guard-release-managed-files", StringComparison.Ordinal)));

        Assert.AreEqual(JsonValueKind.Object, releaseGuard.ValueKind,
            "The Edit/Write/MultiEdit release-managed-file guard must stay configured in .claude/settings.json " +
            "(command-based hook calling eng/guard-release-managed-files.ps1). " +
            "Moved here from the shipped hooks/hooks.json in `roslyn-mcp-edit-hooks-mis-scoped-cross-repo` (2026-05-21).");
    }

    [TestMethod]
    public void LocalSettings_PostToolUse_KeepsVerifySkillsOnEditHook()
    {
        using var document = LoadLocalSettings();
        var postToolUseHooks = GetHookEntries(document, "PostToolUse");

        var verifySkillsHook = postToolUseHooks.SingleOrDefault(entry =>
            GetMatcher(entry) == "Edit|Write|MultiEdit" &&
            GetCommands(entry).Any(command =>
                command.Contains("verify-skills-on-edit", StringComparison.Ordinal)));

        Assert.AreEqual(JsonValueKind.Object, verifySkillsHook.ValueKind,
            "The Edit/Write/MultiEdit verify-skills-on-edit hook must stay configured in .claude/settings.json " +
            "(command-based hook calling eng/verify-skills-on-edit.ps1). " +
            "Moved here from the shipped hooks/hooks.json in `roslyn-mcp-edit-hooks-mis-scoped-cross-repo` (2026-05-21).");
    }

    [TestMethod]
    public void LocalSettings_RoslynAllowlistKeepsBareAndPluginPrefixesInParity()
    {
        using var document = LoadLocalSettings();
        var allowlist = document.RootElement
            .GetProperty("permissions")
            .GetProperty("allow")
            .EnumerateArray()
            .Select(entry => entry.GetString() ?? string.Empty)
            .ToList();

        var bareTools = GetAllowedRoslynTools(allowlist, BareRoslynPrefix);
        var pluginTools = GetAllowedRoslynTools(allowlist, PluginRoslynPrefix);

        Assert.IsGreaterThan(0, bareTools.Count, "The local Roslyn allowlist must not be empty.");
        CollectionAssert.AreEquivalent(bareTools, pluginTools,
            "Every read-side Roslyn tool allowed under one supported prefix must be allowed under the other.");
    }

    [TestMethod]
    public async Task ReleaseManagedGuard_FailsClosedOnMalformedNonemptyInput_WithoutEchoingPayload()
    {
        const string secretSentinel = "SECRET-HOOK-PAYLOAD";
        var cases = new (string Name, string Input, int ExpectedExit)[]
        {
            ("empty compatibility input", string.Empty, 0),
            ("valid unmanaged path", "{\"tool_input\":{\"file_path\":\"src/Foo.cs\"}}", 0),
            ("valid managed path", "{\"tool_input\":{\"file_path\":\"Directory.Build.props\"}}", 2),
            ("invalid json", "{" + secretSentinel, 2),
            ("null payload", "null", 2),
            ("scalar payload", "\"payload\"", 2),
            ("missing tool input", "{}", 2),
            ("wrong tool input shape", "{\"tool_input\":[]}", 2),
            ("missing file path", "{\"tool_input\":{}}", 2),
            ("wrong file path type", "{\"tool_input\":{\"file_path\":7}}", 2),
            ("blank file path", "{\"tool_input\":{\"file_path\":\"   \"}}", 2),
        };

        foreach (var testCase in cases)
        {
            var result = await RunReleaseManagedGuardAsync(testCase.Input);
            Assert.AreEqual(testCase.ExpectedExit, result.ExitCode,
                $"Unexpected exit for {testCase.Name}. stderr={result.StdErr}");
            Assert.IsFalse(result.StdErr.Contains(secretSentinel, StringComparison.Ordinal),
                $"Malformed-input diagnostics must classify, not echo, the payload. stderr={result.StdErr}");
        }
    }

    [TestMethod]
    public async Task ReleaseManagedGuard_ScopesManagedPathsAndSentinelsToCheckout()
    {
        var tempRoot = Path.Combine(TestTempRoot.Current, $"rmcp-guard-checkouts-{Guid.NewGuid():N}");
        var primary = Path.Combine(tempRoot, "primary");
        var linked = Path.Combine(tempRoot, "linked");
        var unrelated = Path.Combine(tempRoot, "unrelated");
        Directory.CreateDirectory(primary);
        Directory.CreateDirectory(unrelated);
        var linkedCreated = false;
        try
        {
            await RunGitAsync(primary, "init");
            await RunGitAsync(primary, "-c", "user.name=Hook Test", "-c", "user.email=hook-test@example.invalid",
                "commit", "--allow-empty", "-m", "initial");
            await RunGitAsync(primary, "worktree", "add", "--detach", linked);
            linkedCreated = true;
            await RunGitAsync(unrelated, "init");

            var linkedProps = Path.Combine(linked, "Directory.Build.props");
            var linkedHook = Path.Combine(linked, "hooks", "hooks.json");
            var linkedBan = Path.Combine(linked, "nested", "BannedSymbols.txt");
            var primaryBan = Path.Combine(primary, "BannedSymbols.txt");
            var primarySentinel = Path.Combine(primary, ".release-managed-edit-allowed");
            var linkedSentinel = Path.Combine(linked, ".release-managed-edit-allowed");

            await AssertGuardExitAsync(primary, linkedProps, 2);
            await AssertGuardExitAsync(primary, linkedHook, 2);
            await AssertGuardExitAsync(primary, linkedBan, 2);
            await AssertGuardExitAsync(primary, Path.Combine(unrelated, "CHANGELOG.md"), 0);
            await AssertGuardExitAsync(primary, Path.Combine(unrelated, "BannedSymbols.txt"), 0);
            await AssertGuardExitAsync(primary, Path.Combine(tempRoot, "BannedSymbols.txt"), 0);

            File.WriteAllText(primarySentinel, string.Empty);
            await AssertGuardExitAsync(primary, primaryBan, 0);
            var denied = await RunReleaseManagedGuardAsync(GuardInput(linkedBan), primary);
            Assert.AreEqual(2, denied.ExitCode, denied.StdErr);
            StringAssert.Contains(denied.StdErr.Replace('\\', '/'), linkedSentinel.Replace('\\', '/'));
            await AssertGuardExitAsync(primary, linkedProps, 2);

            File.WriteAllText(linkedSentinel, string.Empty);
            await AssertGuardExitAsync(primary, linkedProps, 0);
            await AssertGuardExitAsync(primary, linkedBan, 0);
            File.Delete(primarySentinel);
            await AssertGuardExitAsync(primary, primaryBan, 2);
        }
        finally
        {
            if (linkedCreated)
            {
                await RunGitAsync(primary, "worktree", "remove", "--force", linked);
            }
            TestFixtureFileSystem.DeleteDirectoryIfExists(tempRoot);
        }
    }

    // ----- Helpers -----

    private static JsonDocument LoadShippedHooks()
        => LoadJsonConfig(Path.Combine("hooks", "hooks.json"));

    private static JsonDocument LoadLocalSettings()
        => LoadJsonConfig(Path.Combine(".claude", "settings.json"));

    private static JsonDocument LoadJsonConfig(string relativePath)
    {
        var path = FindRepoRootFile(relativePath);
        return JsonDocument.Parse(File.ReadAllText(path));
    }

    private static string FindRepoRootFile(string relativePath)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, relativePath);
            if (File.Exists(candidate))
            {
                return candidate;
            }

            directory = directory.Parent;
        }

        throw new FileNotFoundException($"Could not find {relativePath} from {AppContext.BaseDirectory}.");
    }

    private static IReadOnlyList<JsonElement> GetHookEntries(JsonDocument document, string phase)
    {
        var root = document.RootElement;
        if (!root.TryGetProperty("hooks", out var hooks) ||
            !hooks.TryGetProperty(phase, out var phaseElement))
        {
            return Array.Empty<JsonElement>();
        }

        return phaseElement.EnumerateArray().ToList();
    }

    private static string GetMatcher(JsonElement entry)
        => entry.GetProperty("matcher").GetString() ?? string.Empty;

    private static void AssertMatcherCoversRoslynPrefixes(string matcher, string toolName)
    {
        var anchoredMatcher = $"^(?:{matcher})$";
        Assert.IsTrue(Regex.IsMatch($"{BareRoslynPrefix}{toolName}", anchoredMatcher),
            $"Matcher '{matcher}' must cover the bare Roslyn prefix for {toolName}.");
        Assert.IsTrue(Regex.IsMatch($"{PluginRoslynPrefix}{toolName}", anchoredMatcher),
            $"Matcher '{matcher}' must cover the marketplace-plugin Roslyn prefix for {toolName}.");
        Assert.IsFalse(Regex.IsMatch($"mcp__other__{toolName}", anchoredMatcher),
            $"Matcher '{matcher}' must not widen to unrelated MCP servers.");
    }

    private static List<string> GetAllowedRoslynTools(IEnumerable<string> allowlist, string prefix)
        => allowlist
            .Where(entry => entry.StartsWith(prefix, StringComparison.Ordinal))
            .Select(entry => entry[prefix.Length..])
            .OrderBy(entry => entry, StringComparer.Ordinal)
            .ToList();

    private static IEnumerable<string> GetPromptTexts(JsonElement entry)
    {
        foreach (var hook in entry.GetProperty("hooks").EnumerateArray())
        {
            if (hook.TryGetProperty("type", out var type) &&
                type.GetString() == "prompt" &&
                hook.TryGetProperty("prompt", out var prompt))
            {
                yield return prompt.GetString() ?? string.Empty;
            }
        }
    }

    private static JsonElement FindEntryByMatcher(IReadOnlyList<JsonElement> entries, string toolName)
        => entries.Single(entry => Regex.IsMatch($"{PluginRoslynPrefix}{toolName}", $"^(?:{GetMatcher(entry)})$"));

    private static async Task<GuardResult> RunHookCommandAsync(string command)
    {
        // Claude Code runs shell-form hooks under sh / Git Bash, or PowerShell; try POSIX sh first.
        var (fileName, args) = FindOnPath("sh") is { } sh
            ? (sh, new[] { "-c", command })
            : ("pwsh", new[] { "-NoProfile", "-Command", command });
        var startInfo = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var argument in args)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Failed to start hook command shell.");
        process.StandardInput.Close();
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (!process.HasExited)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None);
            throw;
        }
        return new GuardResult(process.ExitCode, await stdoutTask, await stderrTask);
    }

    private static string? FindOnPath(string executable)
    {
        var extensions = OperatingSystem.IsWindows() ? new[] { ".exe" } : new[] { string.Empty };
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
                     .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var extension in extensions)
            {
                var candidate = Path.Combine(directory, executable + extension);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    private static IEnumerable<string> GetCommands(JsonElement entry)
    {
        foreach (var hook in entry.GetProperty("hooks").EnumerateArray())
        {
            if (hook.TryGetProperty("type", out var type) &&
                type.GetString() == "command" &&
                hook.TryGetProperty("command", out var command))
            {
                yield return command.GetString() ?? string.Empty;
            }
        }
    }

    private static string GuardInput(string path)
        => JsonSerializer.Serialize(new { tool_input = new { file_path = path } });

    private static async Task AssertGuardExitAsync(string projectRoot, string path, int expectedExit)
    {
        var result = await RunReleaseManagedGuardAsync(GuardInput(path), projectRoot);
        Assert.AreEqual(expectedExit, result.ExitCode, $"Path: {path}; stderr: {result.StdErr}");
    }

    private static async Task RunGitAsync(string directory, params string[] args)
    {
        var startInfo = new ProcessStartInfo("git")
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var argument in args)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Failed to start git for release guard test.");
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.AreEqual(0, process.ExitCode, $"git {string.Join(' ', args)}: {await stdoutTask} {await stderrTask}");
    }

    private static async Task<GuardResult> RunReleaseManagedGuardAsync(string input, string? projectRoot = null)
    {
        var scriptPath = FindRepoRootFile(Path.Combine("eng", "guard-release-managed-files.ps1"));
        var tempRoot = Path.Combine(Path.GetTempPath(), $"rmcp-hook-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var startInfo = new ProcessStartInfo("pwsh")
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            startInfo.ArgumentList.Add("-NoProfile");
            startInfo.ArgumentList.Add("-File");
            startInfo.ArgumentList.Add(scriptPath);
            startInfo.Environment["CLAUDE_PROJECT_DIR"] = projectRoot ?? tempRoot;

            using var process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("Failed to start release-managed guard process.");
            await process.StandardInput.WriteAsync(input);
            process.StandardInput.Close();
            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException) when (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
                throw;
            }
            return new GuardResult(process.ExitCode, await stdoutTask, await stderrTask);
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    private sealed record GuardResult(int ExitCode, string StdOut, string StdErr);
}
