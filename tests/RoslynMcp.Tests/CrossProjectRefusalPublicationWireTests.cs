using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using RoslynMcp.Core.Models;
using RoslynMcp.Core.Services;
using RoslynMcp.Roslyn.Contracts;
using RoslynMcp.Roslyn.Services;
using RoslynMcp.Tests.Helpers;
using RoslynMcp.Tests.TestInfrastructure;

namespace RoslynMcp.Tests;

[TestClass]
public sealed class CrossProjectRefusalPublicationWireTests
{
    private const string Legacy = "2025-11-25";
    private const string Modern = "2026-07-28";
    private const string Move = "move_type_to_project_preview";
    private const string Extract = "extract_interface_cross_project_preview";
    private const string Invert = "dependency_inversion_preview";
    private const string Wire = "extract_and_wire_interface_preview";
    private const string SourceType = "WireService";
    private const string MissingType = "MissingWireService";
    private const string MissingProject = "MissingWireProject";
    private const string InterfaceName = "IWireContract";
    private const string SourceName = "SelectedSource.cs";
    private const string AbsentName = "UnlistedSource.cs";
    private const string RegistrationName = "ServiceRegistration.cs";

    public static IEnumerable<object[]> ProducerCases()
    {
        foreach (var protocol in new[] { Legacy, Modern })
            foreach (var tool in new[] { Move, Extract, Invert, Wire })
            {
                yield return [protocol, tool, "missing-type"];
                yield return [protocol, tool, "missing-project"];
                yield return [protocol, tool, "destination"];
                if (tool != Move)
                    yield return [protocol, tool, "compiled-conflict"];
            }
    }

    [TestMethod]
    [DynamicData(nameof(ProducerCases))]
    public async Task DirectRefusal_PublishesCorrectionAndPreservesPublicIdentity(
        string protocol, string tool, string scenario)
    {
        using var fixture = new WorkspaceFixture();
        if (scenario == "destination")
        {
            var file = tool == Move ? SourceName : InterfaceName + ".cs";
            File.WriteAllText(Path.Combine(fixture.Target, file), "namespace Contracts; public class ExistingFile { }");
        }
        else if (scenario == "compiled-conflict")
        {
            File.WriteAllText(Path.Combine(fixture.Target, "OtherDeclaration.cs"),
                $"namespace Contracts; public interface {InterfaceName} {{ }}");
        }

        var label = $"{protocol}-{tool}-{scenario}";
        await using var harness = await CreateHarnessAsync(label, protocol, fixture);
        var id = await LoadAsync(harness, fixture);
        var manager = Manager(harness);
        var baseline = manager.GetCurrentSolution(id);
        var version = manager.GetCurrentVersion(id);
        var files = InterfaceExtractionTestContext.Snapshot(fixture.Root);
        var args = Arguments(tool, id, fixture.SourcePath,
            scenario == "missing-type" ? MissingType : SourceType,
            scenario == "missing-project" ? MissingProject : "Contracts");

        var response = await CallAsync(harness, tool, args, protocol);
        AssertNoEffects(harness, fixture, id, baseline, version, files);
        var message = ReadRefusal(response, tool,
            scenario == "missing-project" ? "NotFound" : "InvalidOperation",
            scenario == "missing-project" ? "KeyNotFoundException" : "InvalidOperationException");

        switch (scenario)
        {
            case "missing-type":
                StringAssert.Contains(message, "not found in the source document");
                AssertOmitted(response, message, MissingType);
                StringAssert.Contains(message, "Select a declaration");
                break;
            case "missing-project":
                Assert.AreEqual(
                    "Requested project was not found. Loaded projects: Consumer, Contracts, Producer. " +
                    "Use workspace_status with verbose=true to inspect loaded project names, then pass a matching projectName.",
                    message);
                AssertOmitted(response, message, MissingProject);
                break;
            case "destination":
                StringAssert.Contains(message, tool == Move
                    ? "Target file already exists"
                    : "Target interface file already exists");
                AssertOmitted(response, message, tool == Move ? SourceName : InterfaceName + ".cs", fixture.Root);
                StringAssert.Contains(message, "destination");
                break;
            case "compiled-conflict":
                StringAssert.Contains(message, "already exists in project 'Contracts'");
                StringAssert.Contains(message, "namespace 'Contracts'");
                StringAssert.Contains(message, "Choose a different interface name");
                AssertOmitted(response, message, InterfaceName);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(scenario));
        }
    }

    [TestMethod]
    [DataRow(Legacy, false)]
    [DataRow(Legacy, true)]
    [DataRow(Modern, false)]
    [DataRow(Modern, true)]
    public async Task ExtractAndWire_RegistrationRefusal_PreservesProducerAndHidesFile(
        string protocol, bool linked)
    {
        using var fixture = new WorkspaceFixture();
        var registrationPath = fixture.AddRegistration(linked);
        var label = $"{protocol}-{Wire}-{(linked ? "divergent-registration" : "unmapped-registration")}";
        await using var harness = await CreateHarnessAsync(label, protocol, fixture, registrationPath);
        var id = await LoadAsync(harness, fixture);
        var manager = Manager(harness);
        var baseline = manager.GetCurrentSolution(id);
        var version = manager.GetCurrentVersion(id);
        var files = InterfaceExtractionTestContext.Snapshot(fixture.Root);
        var documentIds = baseline.GetDocumentIdsWithFilePath(registrationPath).ToArray();
        Assert.HasCount(linked ? 2 : 0, documentIds);
        if (linked)
        {
            var alternate = baseline.WithDocumentText(documentIds[1],
                SourceText.From("namespace Companion; public class SecondRegistrationSnapshot { }"));
            manager.UseSnapshot(alternate);
        }

        var args = Arguments(Wire, id, fixture.SourcePath, SourceType, "Contracts", updateDi: true);
        var response = await CallAsync(harness, Wire, args, protocol);
        manager.UseSnapshot(null);
        AssertNoEffects(harness, fixture, id, baseline, version, files);
        var message = ReadRefusal(response, Wire, "InvalidOperation", "InvalidOperationException");

        StringAssert.Contains(message, linked ? "divergent content" : "not mapped");
        AssertOmitted(response, message, RegistrationName, fixture.Root);
        StringAssert.Contains(message, linked ? "Reload" : "Include");
    }

    public static IEnumerable<object[]> DocumentCases()
    {
        foreach (var protocol in new[] { Legacy, Modern })
            foreach (var tool in new[] { Extract, Wire })
                foreach (var scenario in new[] { "missing", "reloaded-missing", "recovered" })
                    yield return [protocol, tool, scenario];
    }

    [TestMethod]
    [DynamicData(nameof(DocumentCases))]
    public async Task SharedDocumentRefusal_PreservesRealReloadAndRetry(
        string protocol, string tool, string scenario)
    {
        using var fixture = new WorkspaceFixture();
        var label = $"{protocol}-{tool}-{scenario}";
        await using var harness = await CreateHarnessAsync(label, protocol, fixture);
        var id = await LoadAsync(harness, fixture);
        var manager = Manager(harness);
        var baseline = manager.GetCurrentSolution(id);
        var version = manager.GetCurrentVersion(id);
        var files = InterfaceExtractionTestContext.Snapshot(fixture.Root);
        var absentPath = Path.Combine(fixture.Root, "Producer", AbsentName);
        var recovered = scenario == "recovered";
        var reload = scenario != "missing";
        var path = recovered ? fixture.SourcePath : absentPath;
        var reloads = 0;
        var reloadedVersion = version;
        Solution? reloadedSnapshot = null;
        manager.WorkspaceReloaded += ObserveReload;
        manager.WatchDocumentLookup(path, recoverOnRetry: recovered);
        if (reload)
            harness.Server.Services!.GetRequiredService<IFileWatcherService>().MarkStale(id, StaleReasons.ExternalEdit);

        var response = await CallAsync(harness, tool,
            Arguments(tool, id, path, SourceType, "Contracts"), protocol);
        manager.StopWatchingLookup();
        manager.WorkspaceReloaded -= ObserveReload;

        Assert.AreEqual(reload ? 1 : 0, reloads);
        CollectionAssert.AreEqual(reload ? new[] { false, true } : new[] { false }, manager.Attempts.ToArray());
        var metrics = response.Payload["_meta"]!.AsObject();
        if (reload)
        {
            Assert.IsTrue(reloadedVersion > version);
            Assert.AreEqual("auto-reloaded", metrics["staleAction"]?.GetValue<string>());
            Assert.AreEqual(true, metrics["retriedAfterReload"]?.GetValue<bool>());
            if (recovered)
                Assert.IsFalse(metrics.ContainsKey("reloadConfirmedNotFound"));
            else
                Assert.AreEqual(true, metrics["reloadConfirmedNotFound"]?.GetValue<bool>());
        }
        else
        {
            Assert.IsFalse(metrics.ContainsKey("staleAction"));
            Assert.IsFalse(metrics.ContainsKey("retriedAfterReload"));
        }

        if (recovered)
        {
            Assert.IsFalse(response.Result["isError"]?.GetValue<bool>() == true);
            var previewToken = response.Payload["previewToken"]!.GetValue<string>();
            Assert.IsFalse(string.IsNullOrWhiteSpace(previewToken));
            Assert.IsTrue(response.Payload["changes"]!.AsArray().Count > 0);
            AssertStores(harness, id, tool, previewToken);
            Assert.AreSame(reloadedSnapshot, manager.GetCurrentSolution(id));
            Assert.AreEqual(reloadedVersion, manager.GetCurrentVersion(id));
            AssertFilesUnchanged(fixture, files);
            return;
        }

        AssertNoEffects(harness, fixture, id, reloadedSnapshot ?? baseline, reloadedVersion, files);
        var message = ReadRefusal(response, tool, "InvalidOperation", "InvalidOperationException");
        StringAssert.Contains(message, "Document not found");
        AssertOmitted(response, message, AbsentName, fixture.Root);
        StringAssert.Contains(message, "Select a C# document");

        void ObserveReload(string workspaceId)
        {
            if (workspaceId != id)
                return;
            reloads++;
            reloadedVersion = manager.GetCurrentVersion(id);
            reloadedSnapshot = manager.CurrentUnmodified(id);
        }
    }

    private static Task<InMemoryMcpClientServerHarness> CreateHarnessAsync(
        string label, string protocol, WorkspaceFixture fixture, string? registrationPath = null) =>
        ProductionParityMcpHarness.CreateAsync($"cross-refusal-{label}", protocol, services =>
        {
            services.AddSingleton(new SecurityOptions { SanctionedRoots = [fixture.Root] });
            services.AddSingleton<IPreviewStore>(_ => new TrackingPreviewStore(new PreviewStore()));
            services.AddSingleton<ICompositePreviewStore>(_ => new ObservedCompositeStore(new CompositePreviewStore()));
            services.AddSingleton(provider => WorkspaceManager.CreateProviderOwned(
                provider.GetRequiredService<ILogger<WorkspaceManager>>(),
                provider.GetRequiredService<IPreviewStore>(),
                provider.GetRequiredService<IFileWatcherService>(),
                provider.GetService<WorkspaceManagerOptions>(), provider.GetService<IWorkspaceCacheStore>(),
                provider.GetService<Lazy<IWorkspaceExecutionGate>>(), provider.GetService<TimeProvider>()));
            services.AddSingleton<IWorkspaceManager>(provider =>
                new SnapshotWorkspaceManager(provider.GetRequiredService<WorkspaceManager>()));
            if (registrationPath is not null)
                services.AddSingleton<IDiRegistrationService>(new RegistrationFixture(registrationPath));
        });

    private static SnapshotWorkspaceManager Manager(InMemoryMcpClientServerHarness harness) =>
        (SnapshotWorkspaceManager)harness.Server.Services!.GetRequiredService<IWorkspaceManager>();

    private static async Task<string> LoadAsync(InMemoryMcpClientServerHarness harness, WorkspaceFixture fixture)
    {
        var loaded = await harness.Client.CallToolAsync("workspace_load",
            new Dictionary<string, object?> { ["path"] = fixture.SolutionPath }, cancellationToken: CancellationToken.None);
        Assert.IsFalse(loaded.IsError == true);
        return JsonNode.Parse(loaded.Content.OfType<TextContentBlock>().Single().Text)!["workspaceId"]!.GetValue<string>();
    }

    private static Dictionary<string, object?> Arguments(
        string tool, string workspaceId, string sourcePath, string typeName, string projectName, bool updateDi = false)
    {
        var args = new Dictionary<string, object?>
        {
            ["workspaceId"] = workspaceId,
            [tool == Move ? "sourceFilePath" : "filePath"] = sourcePath,
            ["typeName"] = typeName,
            [tool == Invert ? "interfaceProjectName" : "targetProjectName"] = projectName,
        };
        if (tool != Move)
            args["interfaceName"] = InterfaceName;
        if (tool == Wire)
            args["updateDiRegistrations"] = updateDi;
        return args;
    }

    private sealed record WireResponse(string Raw, JsonObject Result, JsonObject Payload);

    private static async Task<WireResponse> CallAsync(InMemoryMcpClientServerHarness harness, string tool,
        Dictionary<string, object?> args, string protocol)
    {
        Assert.AreEqual(protocol, harness.Client.NegotiatedProtocolVersion);
        var prior = harness.RawServerMessages.Count;
        await harness.Client.CallToolAsync(tool, args, cancellationToken: CancellationToken.None);
        var messages = harness.RawServerMessages.Skip(prior).ToArray();

        var (raw, frame) = messages.Select(raw => (Raw: raw, Frame: JsonNode.Parse(raw)!.AsObject()))
            .Single(item => item.Frame.ContainsKey("id") && (item.Frame.ContainsKey("result") || item.Frame.ContainsKey("error")));
        CollectionAssert.AreEquivalent(new[] { "jsonrpc", "id", "result" }, frame.Select(node => node.Key).ToArray(), raw);
        Assert.AreEqual("2.0", frame["jsonrpc"]?.GetValue<string>(), raw);
        var result = frame["result"]!.AsObject();
        if (protocol == Modern)
        {
            Assert.AreEqual("complete", result["resultType"]?.GetValue<string>(), raw);
            Assert.IsNotNull(result["_meta"]?["io.modelcontextprotocol/serverInfo"], raw);
        }
        else
        {
            Assert.IsFalse(result.ContainsKey("resultType"), raw);
        }

        var content = result["content"]!.AsArray();
        Assert.HasCount(1, content, raw);
        var block = content[0]!.AsObject();
        CollectionAssert.AreEquivalent(new[] { "type", "text" }, block.Select(node => node.Key).ToArray(), raw);
        Assert.AreEqual("text", block["type"]!.GetValue<string>(), raw);
        return new(raw, result, JsonNode.Parse(block["text"]!.GetValue<string>())!.AsObject());
    }

    private static string ReadRefusal(WireResponse response, string tool, string category, string exceptionType)
    {
        var (raw, result, payload) = response;
        var resultKeys = result.ContainsKey("resultType")
            ? new[] { "content", "isError", "resultType", "_meta" }
            : new[] { "content", "isError" };
        CollectionAssert.AreEquivalent(resultKeys, result.Select(node => node.Key).ToArray(), raw);
        Assert.AreEqual(true, result["isError"]?.GetValue<bool>(), raw);
        CollectionAssert.AreEquivalent(new[] { "error", "category", "tool", "message", "exceptionType", "_meta" },
            payload.Select(node => node.Key).ToArray(), raw);
        Assert.AreEqual(true, payload["error"]?.GetValue<bool>(), raw);
        Assert.AreEqual(category, payload["category"]?.GetValue<string>(), raw);
        Assert.AreEqual(tool, payload["tool"]?.GetValue<string>(), raw);
        Assert.AreEqual(exceptionType, payload["exceptionType"]?.GetValue<string>(), raw);
        return payload["message"]!.GetValue<string>();
    }

    private static void AssertOmitted(WireResponse response, string message, params string[] values)
    {
        foreach (var value in values)
        {
            Assert.IsFalse(message.Contains(value, StringComparison.OrdinalIgnoreCase), response.Raw);
            Assert.IsFalse(response.Raw.Contains(value, StringComparison.OrdinalIgnoreCase), response.Raw);
            var rendered = JsonSerializer.Serialize(value)[1..^1];
            Assert.IsFalse(response.Raw.Contains(rendered, StringComparison.OrdinalIgnoreCase), response.Raw);
        }
    }

    private static void AssertNoEffects(InMemoryMcpClientServerHarness harness, WorkspaceFixture fixture,
        string workspaceId, Solution baseline, int version, Dictionary<string, byte[]> files)
    {
        var manager = Manager(harness);
        Assert.AreSame(baseline, manager.GetCurrentSolution(workspaceId));
        Assert.AreEqual(version, manager.GetCurrentVersion(workspaceId));
        AssertStores(harness, workspaceId);
        AssertFilesUnchanged(fixture, files);
    }

    private static void AssertFilesUnchanged(WorkspaceFixture fixture, Dictionary<string, byte[]> files)
    {
        var after = InterfaceExtractionTestContext.Snapshot(fixture.Root);
        CollectionAssert.AreEquivalent(files.Keys.ToArray(), after.Keys.ToArray());
        InterfaceExtractionTestContext.AssertSnapshot(files);
    }

    private static void AssertStores(InMemoryMcpClientServerHarness harness, string id, string? successfulTool = null,
        string? token = null)
    {
        var services = harness.Server.Services!;
        var ordinary = (TrackingPreviewStore)services.GetRequiredService<IPreviewStore>();
        var composite = (ObservedCompositeStore)services.GetRequiredService<ICompositePreviewStore>();
        var expectedOrdinary = token is not null && successfulTool != Wire ? new[] { token } : [];
        var expectedComposite = token is not null && successfulTool == Wire ? new[] { token } : [];
        CollectionAssert.AreEqual(expectedOrdinary, ordinary.GetRedeemableTokens(id).ToArray());
        CollectionAssert.AreEqual(expectedComposite, composite.Tokens.ToArray());
    }

    private sealed class WorkspaceFixture : IDisposable
    {
        public string Root { get; } = Path.Combine(TestTempRoot.Current, Guid.NewGuid().ToString("N"));
        public string SolutionPath => Path.Combine(Root, "CrossRefusal.slnx");
        public string SourcePath => Path.Combine(Root, "Producer", SourceName);
        public string Target => Path.Combine(Root, "Contracts");

        public WorkspaceFixture()
        {
            WriteProject("Producer", "");
            WriteProject("Contracts", "");
            WriteProject("Consumer", "");
            File.WriteAllText(SolutionPath, """
                <Solution>
                  <Project Path="Producer/Producer.csproj" />
                  <Project Path="Contracts/Contracts.csproj" />
                  <Project Path="Consumer/Consumer.csproj" />
                </Solution>
                """);
            File.WriteAllText(SourcePath, $"namespace Producer; public class {SourceType} {{ public int Read() => 4; }}");
        }

        public string AddRegistration(bool linked)
        {
            var path = Path.Combine(Root, "Consumer", RegistrationName);
            File.WriteAllText(path, "namespace Consumer; public class Registry { " +
                "public void AddSingleton<T>() { } public void Configure() { AddSingleton<WireService>(); } }");
            if (linked)
            {
                WriteProject("Consumer", """
                    <ItemGroup>
                      <ProjectReference Include="../Producer/Producer.csproj" />
                      <Using Include="Producer" />
                    </ItemGroup>
                    """);
                WriteProject("Contracts", """
                    <ItemGroup><Compile Include="../Consumer/ServiceRegistration.cs" /></ItemGroup>
                    """);
            }
            else
            {
                WriteProject("Consumer", """
                    <ItemGroup><Compile Remove="ServiceRegistration.cs" /></ItemGroup>
                    """);
            }
            return path;
        }

        private void WriteProject(string name, string items)
        {
            var directory = Directory.CreateDirectory(Path.Combine(Root, name));
            File.WriteAllText(Path.Combine(directory.FullName, name + ".csproj"), $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  {items}
                </Project>
                """);
        }

        public void Dispose() => TestFixtureFileSystem.DeleteDirectoryIfExists(Root);
    }

    private sealed class SnapshotWorkspaceManager(IWorkspaceManager inner) : DelegatingWorkspaceManager(inner)
    {
        private Solution? _snapshot;
        private string? _watchedPath;
        private bool _recoverOnRetry;
        private readonly List<bool> _attempts = [];

        public IReadOnlyList<bool> Attempts => _attempts;

        public Solution CurrentUnmodified(string id) => base.GetCurrentSolution(id);

        public void UseSnapshot(Solution? snapshot) => _snapshot = snapshot;

        public void WatchDocumentLookup(string path, bool recoverOnRetry)
        {
            _watchedPath = path;
            _recoverOnRetry = recoverOnRetry;
        }

        public void StopWatchingLookup() => _watchedPath = null;

        public override Solution GetCurrentSolution(string workspaceId)
        {
            var solution = _snapshot ?? base.GetCurrentSolution(workspaceId);
            if (_watchedPath is not { } path || AmbientGateMetrics.Current is not { } metrics)
                return solution;

            var retried = metrics.RetriedAfterReload == true;
            if (!_attempts.Contains(retried))
                _attempts.Add(retried);
            if (!_recoverOnRetry || retried)
                return solution;
            return solution.RemoveDocument(solution.GetDocumentIdsWithFilePath(path).Single());
        }
    }

    private sealed class RegistrationFixture(string path) : IDiRegistrationService
    {
        private readonly DiRegistrationDto[] _registrations =
            [new(SourceType, SourceType, "Singleton", path, 1, "AddSingleton")];

        public Task<IReadOnlyList<DiRegistrationDto>> GetDiRegistrationsAsync(
            string workspaceId, string? projectFilter, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<DiRegistrationDto>>(_registrations);

        public Task<DiRegistrationScanResult> GetDiRegistrationsWithOverridesAsync(
            string workspaceId, string? projectFilter, CancellationToken ct) =>
            Task.FromResult(new DiRegistrationScanResult(_registrations, []));
    }

    private sealed class ObservedCompositeStore(ICompositePreviewStore inner) : ICompositePreviewStore
    {
        public List<string> Tokens { get; } = [];

        public string Store(string workspaceId, int workspaceVersion, string description,
            IReadOnlyList<CompositeFileMutation> mutations)
        {
            var token = inner.Store(workspaceId, workspaceVersion, description, mutations);
            Tokens.Add(token);
            return token;
        }

        public (string WorkspaceId, int WorkspaceVersion, string Description, IReadOnlyList<CompositeFileMutation> Mutations)?
            Retrieve(string token, string? gatedWorkspaceId) => inner.Retrieve(token, gatedWorkspaceId);

        public void Invalidate(string token) => inner.Invalidate(token);

        public string? PeekWorkspaceId(string token) => inner.PeekWorkspaceId(token);

        public IReadOnlyList<string>? PeekChangedPaths(string token) => inner.PeekChangedPaths(token);
    }
}
