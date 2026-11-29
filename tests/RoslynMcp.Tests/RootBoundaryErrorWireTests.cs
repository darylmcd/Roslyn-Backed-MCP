using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using RoslynMcp.Core.Services;
using RoslynMcp.Host.Stdio;
using RoslynMcp.Host.Stdio.Catalog;
using RoslynMcp.Host.Stdio.Middleware;
using RoslynMcp.Host.Stdio.Tools;
using RoslynMcp.Roslyn;
using RoslynMcp.Roslyn.Services;
using RoslynMcp.Tests.Helpers;

// The deprecated MCP Roots surface is intentionally isolated to this compatibility fixture, matching
// the equally isolated production adapter and McpRootsTestServerFactory.
#pragma warning disable MCP9005

namespace RoslynMcp.Tests;

/// <summary>
/// Real wire contract for <c>root-boundary-argument-refusals-public-message</c>: the production
/// <see cref="ClientRootPathValidator"/> runs behind the production <see cref="StructuredCallToolFilter"/>
/// over a real in-memory MCP client/server pair, and the assertions read the error envelope the
/// client actually receives — in both supported protocol eras (<c>2026-07-28</c> and
/// <c>2025-11-25</c>). Pins:
/// <list type="bullet">
///   <item>Caller boundary denials (path outside the configured roots) stay
///   <c>InvalidArgument</c> with the exact <see cref="ArgumentException"/> identity, the opaque
///   redaction message and no <c>schemaHint</c>.</item>
///   <item>Configured-root canonicalization faults are <c>InvalidOperation</c> with a safe,
///   path-free message — never <c>InvalidArgument</c>.</item>
///   <item>Client-advertised MCP Roots are ignored in both protocol eras (never requested, never
///   narrow or widen the configured boundary).</item>
///   <item>Pre-cancelled validation calls propagate cancellation without turning into a tool error.</item>
/// </list>
/// </summary>
[TestClass]
public sealed class RootBoundaryErrorWireTests
{
    private const string _probeTool = "root_boundary_wire_probe";
    private const string _outsideRootMessage = "The requested path is outside the configured sanctioned-root boundary.";

    // A NUL byte makes Path.GetFullPath throw ArgumentException on every platform, which is the
    // canonicalization failure shape the boundary maps.
    private const string _unusableRoot = "unusable\0root";

    public static IEnumerable<object?[]> ProtocolEras()
    {
        yield return [null];
        yield return ["2025-11-25"];
    }

    [TestMethod]
    [DynamicData(nameof(ProtocolEras))]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task OutsideConfiguredRoot_IsInvalidArgument_WithOpaqueRefusalAndNoSchemaHint(string? protocolVersion)
    {
        var (root, outside) = CreateRoots();
        await using var harness = await CreateHarnessAsync(protocolVersion, [root]);

        var envelope = await CallProbeAsync(harness, new Dictionary<string, object?> { ["path"] = outside });

        AssertEnvelope(envelope, "InvalidArgument", nameof(ArgumentException), _outsideRootMessage);
        Assert.IsFalse(envelope.TryGetProperty("schemaHint", out _),
            "A boundary denial must not carry a schemaHint that would echo parameter metadata.");
        AssertNoPaths(envelope, root, outside);
    }

    [TestMethod]
    [DynamicData(nameof(ProtocolEras))]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task UnusableConfiguredRoot_IsInvalidOperation_WithSafePublicMessage(string? protocolVersion)
    {
        var (root, _) = CreateRoots();
        await using var harness = await CreateHarnessAsync(protocolVersion, [_unusableRoot]);

        var envelope = await CallProbeAsync(harness, new Dictionary<string, object?> { ["path"] = Path.Combine(root, "file.cs") });

        AssertEnvelope(
            envelope,
            "InvalidOperation",
            nameof(InvalidOperationException),
            "A configured sanctioned root could not be canonicalized. Check ROSLYNMCP_SANCTIONED_ROOTS on the server.");
        Assert.IsFalse(envelope.TryGetProperty("schemaHint", out _));
        AssertNoPaths(envelope, root, "unusable");
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task ClientRootsCapability_WithThrowingRootsHandler_IsNotCalled_AndAllowsConfiguredRoot()
    {
        var (root, _) = CreateRoots();
        var insidePath = Path.Combine(root, "file.cs");
        var rootsCalled = false;
        await using var harness = await CreateHarnessAsync(
            "2025-11-25",
            [root],
            rootsHandler: (_, _) =>
            {
                rootsCalled = true;
                throw new InvalidOperationException("client-private-detail:" + root);
            });

        var result = await harness.Client.CallToolAsync(
            _probeTool,
            new Dictionary<string, object?> { ["path"] = insidePath },
            cancellationToken: CancellationToken.None);

        Assert.IsFalse(result.IsError is true);
        Assert.IsFalse(rootsCalled, "Server path validation must not call roots/list.");
        Assert.AreEqual(ClientRootPathValidator.ResolvePath(insidePath), ((TextContentBlock)result.Content![0]).Text);
    }

    [TestMethod]
    [DynamicData(nameof(ProtocolEras))]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task ClientRootsCapability_DifferentAdvertisedRoot_DoesNotNarrowConfiguredRoot(string? protocolVersion)
    {
        var (root, outside) = CreateRoots();
        var clientRoot = Path.Combine(TestTempRoot.Current, "rmcp-wire-client-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(clientRoot);
        var insidePath = Path.Combine(root, "file.cs");
        await using var harness = await CreateHarnessAsync(
            protocolVersion,
            [root],
            rootsHandler: (_, _) => ValueTask.FromResult(new ListRootsResult
            {
                Roots = [new Root { Uri = new Uri(clientRoot).AbsoluteUri }],
            }));

        var allowedResult = await harness.Client.CallToolAsync(
            _probeTool,
            new Dictionary<string, object?> { ["path"] = insidePath },
            cancellationToken: CancellationToken.None);
        Assert.IsFalse(allowedResult.IsError is true);
        Assert.AreEqual(ClientRootPathValidator.ResolvePath(insidePath), ((TextContentBlock)allowedResult.Content![0]).Text);

        var outsideEnvelope = await CallProbeAsync(
            harness,
            new Dictionary<string, object?> { ["path"] = outside });
        AssertEnvelope(outsideEnvelope, "InvalidArgument", nameof(ArgumentException), _outsideRootMessage);
        Assert.IsFalse(outsideEnvelope.TryGetProperty("schemaHint", out _));
        AssertNoPaths(outsideEnvelope, root, outside, clientRoot);
    }

    [TestMethod]
    [Timeout(60_000, CooperativeCancellation = true)]
    public async Task CursorIncident_DifferentAdvertisedClientRoot_AllowsConfiguredRoot_AndStillRefusesOutsideConfiguredRoot()
    {
        MsBuildInitializer.EnsureInitialized();
        var repositoryRoot = TestFixtureFileSystem.FindRepositoryRoot();
        var sampleSolution = TestFixtureFileSystem.FindFixturePath(
            repositoryRoot,
            "SampleSolution",
            "SampleSolution.slnx",
            "SampleSolution.sln");
        var (configuredRoot, configuredSolution) = TestFixtureFileSystem.CreateSampleLibrarySolutionCopy(repositoryRoot, sampleSolution);
        var otherWindowRoot = Path.Combine(TestTempRoot.Current, "rmcp-cursor-other-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(otherWindowRoot);
        var otherWindowSolution = Path.Combine(otherWindowRoot, "OtherWorkspace.slnx");
        File.WriteAllText(otherWindowSolution, "<Solution />");

        try
        {
            var rootsCalled = false;
            await using var harness = await CreateFullHostHarnessAsync(
                "2025-11-25",
                [configuredRoot],
                rootsHandler: (_, _) =>
                {
                    rootsCalled = true;
                    return ValueTask.FromResult(new ListRootsResult
                    {
                        Roots = [new Root { Uri = new Uri(otherWindowRoot).AbsoluteUri }],
                    });
                });

            var loadResult = await harness.Client.CallToolAsync(
                "workspace_load",
                new Dictionary<string, object?>
                {
                    ["path"] = configuredSolution,
                    ["prewarm"] = false,
                    ["autoRestore"] = false,
                },
                cancellationToken: CancellationToken.None);
            Assert.IsFalse(
                loadResult.IsError is true,
                $"workspace_load for a configured sanctioned root must succeed even when the client advertises a different folder: {((TextContentBlock)loadResult.Content![0]).Text}");

            using var loadDocument = JsonDocument.Parse(loadResult.TextPayload());
            var loaded = loadDocument.RootElement;
            Assert.IsFalse(
                string.IsNullOrWhiteSpace(loaded.GetProperty("workspaceId").GetString()),
                $"workspace_load must return a non-empty workspaceId: {loaded.GetRawText()}");
            Assert.IsTrue(
                loaded.GetProperty("isLoaded").GetBoolean(),
                $"workspace_load must report isLoaded=true: {loaded.GetRawText()}");
            Assert.IsGreaterThan(
                0,
                loaded.GetProperty("projectCount").GetInt32(),
                $"workspace_load must load at least one project: {loaded.GetRawText()}");
            Assert.AreEqual(
                ClientRootPathValidator.ResolvePath(configuredSolution),
                ClientRootPathValidator.ResolvePath(loaded.GetProperty("loadedPath").GetString()!));
            Assert.IsFalse(rootsCalled, "workspace_load must not call roots/list.");

            var outsideResult = await harness.Client.CallToolAsync(
                "workspace_load",
                new Dictionary<string, object?>
                {
                    ["path"] = otherWindowSolution,
                    ["prewarm"] = false,
                    ["autoRestore"] = false,
                },
                cancellationToken: CancellationToken.None);
            Assert.IsTrue(outsideResult.IsError is true, "workspace_load outside configured sanctioned roots must fail closed.");
            var outsideEnvelope = JsonDocument.Parse(((TextContentBlock)outsideResult.Content![0]).Text).RootElement.Clone();
            AssertEnvelope(outsideEnvelope, "InvalidArgument", nameof(ArgumentException), _outsideRootMessage);
            Assert.IsFalse(outsideEnvelope.TryGetProperty("schemaHint", out _));
            AssertNoPaths(outsideEnvelope, configuredRoot, otherWindowSolution, otherWindowRoot);
        }
        finally
        {
            TestFixtureFileSystem.DeleteDirectoryIfExists(configuredRoot);
            TestFixtureFileSystem.DeleteDirectoryIfExists(otherWindowRoot);
        }
    }

    [TestMethod]
    [Timeout(30_000, CooperativeCancellation = true)]
    public async Task CancelledValidation_PropagatesCancellation_NotAnInvalidOperation()
    {
        var (root, _) = CreateRoots();
        var rootsCalled = false;
        using var cancellation = new CancellationTokenSource();
        await using var harness = await CreateHarnessAsync(
            "2025-11-25",
            [root],
            rootsHandler: (_, _) =>
            {
                rootsCalled = true;
                return ValueTask.FromResult(new ListRootsResult { Roots = [] });
            });

        await cancellation.CancelAsync();
        var error = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            ClientRootPathValidator.ValidatePathAgainstRootsAsync(
                harness.Server,
                Path.Combine(root, "file.cs"),
                cancellation.Token));

        Assert.IsNotInstanceOfType<PublicInvalidOperationException>(error);
        Assert.IsFalse(rootsCalled);
    }

    private static (string Root, string Outside) CreateRoots()
    {
        var parent = Path.Combine(TestTempRoot.Current, "rmcp-root-wire-" + Guid.NewGuid().ToString("N"));
        var root = Path.Combine(parent, "sanctioned");
        var outside = Path.Combine(parent, "outside", "private.cs");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(Path.GetDirectoryName(outside)!);
        return (root, outside);
    }

    private static async Task<JsonElement> CallProbeAsync(
        InMemoryMcpClientServerHarness harness,
        IReadOnlyDictionary<string, object?> arguments)
    {
        var result = await harness.Client.CallToolAsync(_probeTool, arguments, cancellationToken: CancellationToken.None);
        Assert.IsTrue(result.IsError is true, "The probe must fail with a tool error envelope.");
        var text = ((TextContentBlock)result.Content![0]).Text;
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private static void AssertEnvelope(JsonElement envelope, string category, string exceptionType, string message)
    {
        Assert.AreEqual(category, envelope.GetProperty("category").GetString());
        Assert.AreEqual(exceptionType, envelope.GetProperty("exceptionType").GetString());
        Assert.AreEqual(message, envelope.GetProperty("message").GetString());
    }

    private static void AssertNoPaths(JsonElement envelope, params string[] forbidden)
    {
        var text = envelope.GetRawText();
        foreach (var fragment in forbidden)
        {
            Assert.IsFalse(
                text.Contains(fragment, StringComparison.OrdinalIgnoreCase),
                $"The envelope must not echo '{fragment}': {text}");
        }
    }


    private static Task<InMemoryMcpClientServerHarness> CreateFullHostHarnessAsync(
        string? protocolVersion,
        IReadOnlyList<string> sanctionedRoots,
        Func<ListRootsRequestParams?, CancellationToken, ValueTask<ListRootsResult>>? rootsHandler = null)
    {
        var hostAssembly = typeof(HostAssemblyMarker).Assembly;
        var services = new ServiceCollection();
        services.AddLogging(static logging => logging.ClearProviders());
        services.AddRoslynMcpHostServices(
            new WorkspaceManagerOptions(),
            new ValidationServiceOptions(),
            new PreviewStoreOptions(),
            new ExecutionGateOptions(),
            new SecurityOptions { SanctionedRoots = sanctionedRoots },
            new ScriptingServiceOptions());
        services
            .AddMcpServer()
            .WithToolsFromAssembly(hostAssembly)
            .WithResourcesFromAssembly(hostAssembly)
            .WithPromptsFromAssembly(hostAssembly)
            .WithRequestFilters(static filters =>
            {
                filters.AddListToolsFilter(StaticListResultFilter.CreateTools);
                filters.AddCallToolFilter(StructuredCallToolFilter.Create);
            });
        services.AddRoslynMcpSurfaceRegistrationPolicy(ToolTierSelection.All);

        var provider = services.BuildServiceProvider();
        var serverOptions = provider.GetRequiredService<IOptions<McpServerOptions>>().Value;

        return InMemoryMcpClientServerHarness.CreateAsync(
            transportName: $"root-boundary-full-wire-{protocolVersion ?? "latest"}",
            clientCapabilities: rootsHandler is null ? new ClientCapabilities() : new ClientCapabilities { Roots = new RootsCapability() },
            clientHandlers: rootsHandler is null
                ? new McpClientHandlers()
                : new McpClientHandlers { RootsHandler = rootsHandler },
            disposalFailureContext: "root-boundary-full-wire",
            cancellationToken: CancellationToken.None,
            protocolVersion: protocolVersion,
            serverOptions: serverOptions,
            serverServicesFactory: () => provider);
    }

    private static Task<InMemoryMcpClientServerHarness> CreateHarnessAsync(
        string? protocolVersion,
        IReadOnlyList<string> sanctionedRoots,
        Func<ListRootsRequestParams?, CancellationToken, ValueTask<ListRootsResult>>? rootsHandler = null) =>
        InMemoryMcpClientServerHarness.CreateAsync(
            new InMemoryMcpHarnessOptions(
                TransportName: "root-boundary-wire",
                ClientCapabilities: rootsHandler is null ? new ClientCapabilities() : new ClientCapabilities { Roots = new RootsCapability() },
                ClientHandlers: rootsHandler is null
                    ? new McpClientHandlers()
                    : new McpClientHandlers { RootsHandler = rootsHandler },
                DisposalFailureContext: "root-boundary-wire")
            {
                ProtocolVersion = protocolVersion,
                ServerHostFactory = (serverInput, serverOutput) =>
                {
                    var hostBuilder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder();
                    hostBuilder.Logging.ClearProviders();
                    hostBuilder.Services.AddSingleton(new SecurityOptions { SanctionedRoots = sanctionedRoots });
                    hostBuilder.Services
                        .AddMcpServer()
                        .WithTools<RootBoundaryWireProbeTools>()
                        .WithRequestFilters(static filters =>
                            filters.AddCallToolFilter(StructuredCallToolFilter.Create))
                        .WithStreamServerTransport(serverInput, serverOutput);
                    return hostBuilder.Build();
                },
            },
            CancellationToken.None);


    [McpServerToolType]
    private sealed class RootBoundaryWireProbeTools
    {
        [McpServerTool(Name = _probeTool)]
        public static Task<string> ProbeAsync(
            McpServer server,
            string path,
            CancellationToken cancellationToken = default) =>
            ClientRootPathValidator.ValidatePathAgainstRootsAsync(
                server,
                path,
                cancellationToken);
    }
}
