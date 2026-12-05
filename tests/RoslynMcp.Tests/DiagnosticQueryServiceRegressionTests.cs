using System.Collections.Immutable;
using System.Composition;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Host;
using Microsoft.CodeAnalysis.Host.Mef;
using Microsoft.CodeAnalysis.Text;
using Microsoft.Extensions.Logging.Abstractions;
using RoslynMcp.Core.Models;
using RoslynMcp.Core.Services;
using RoslynMcp.Host.Stdio.Tools;
using RoslynMcp.Roslyn.Contracts;
using RoslynMcp.Roslyn.Services;
using RoslynMcp.Tests.Helpers;

#pragma warning disable RS1036 // Test-only analyzer double; not shipped
#pragma warning disable RS1038 // Test assembly references Workspaces by design
#pragma warning disable RS1041 // Test targets net10 same as product
#pragma warning disable RS2008 // No release tracking for test-only diagnostic descriptors

namespace RoslynMcp.Tests;

[TestClass]
public sealed class DiagnosticQueryServiceRegressionTests
{
    internal const string FixAllDiagnosticId = "RMCPTESTFIX001";
    private const string ConfigurableDiagnosticId = "RMCPTEST001";
    private const string DescriptorFailureDiagnosticId = "RMCPTEST002";
    private const string GeneratorDiagnosticId = "RMCPGEN001";
    private const string ProbeFailureSecret = "C:\\secret\\analyzer-probe.dll?token=do-not-expose";


    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public async Task CompileCheck_MissingCompilationNeverCountsAsCompletedAsync(bool includeCSharp, bool emitValidation)
    {
        var host = MefHostServices.Create(MefHostServices.DefaultAssemblies.Add(typeof(NoCompilationLanguageService).Assembly));
        using var workspace = new AdhocWorkspace(host);
        if (includeCSharp) CreateDiagnosticProject(workspace, analyzer: null, escalateWarningToError: false);
        var project = workspace.AddProject("Unsupported", "NoCompilation");
        Assert.IsFalse(project.SupportsCompilation, "The fixture must exercise a real null compilation.");
        Assert.IsNull(await project.GetCompilationAsync(CancellationToken.None));
        var manager = new VersionedWorkspaceManager("missing-compilation", workspace.CurrentSolution, 1);
        var service = new CompileCheckService(manager, NullLogger<CompileCheckService>.Instance);

        var result = await service.CheckAsync(manager.WorkspaceId,
            new CompileCheckOptions(EmitValidation: emitValidation), CancellationToken.None);

        Assert.IsFalse(result.Success);
        Assert.IsFalse(result.Cancelled);
        Assert.AreEqual(includeCSharp ? 1 : 0, result.CompletedProjects);
        Assert.AreEqual(includeCSharp ? 2 : 1, result.TotalProjects);
        Assert.AreEqual(0, result.ErrorCount);
        StringAssert.Contains(result.RestoreHint, "validation is incomplete");
        StringAssert.Contains(result.RestoreHint, "workspace_status");

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var cancelledResult = await service.CheckAsync(manager.WorkspaceId, new CompileCheckOptions(), cancelled.Token);
        Assert.IsTrue(cancelledResult.Cancelled);
        Assert.IsFalse(cancelledResult.Success);
        Assert.AreEqual(0, cancelledResult.CompletedProjects);
    }

    [ExportLanguageService(typeof(ILanguageService), "NoCompilation"), Shared]
    public sealed class NoCompilationLanguageService : ILanguageService;

    [TestMethod]
    [DataRow(null, false, CompileCheckDto.ScopeSolution)]
    [DataRow("DiagnosticQueryProject", false, CompileCheckDto.ScopeProject)]
    [DataRow("DiagnosticQueryProject", true, CompileCheckDto.ScopeProject)]
    [DataRow(null, true, CompileCheckDto.ScopeFiles)]
    public async Task CompileCheck_ScopeAndProjectPrecedenceAreExplicitAsync(string? projectFilter, bool includeFile, string expectedScope)
    {
        using var workspace = new AdhocWorkspace();
        var project = CreateDiagnosticProject(workspace, analyzer: null, escalateWarningToError: false);
        var manager = new VersionedWorkspaceManager("compile-scope", project.Solution, 1);
        var service = new CompileCheckService(manager, NullLogger<CompileCheckService>.Instance);
        var result = await service.CheckAsync(manager.WorkspaceId,
            new CompileCheckOptions(ProjectFilter: projectFilter,
                FileFilter: includeFile ? project.Documents.Single().FilePath : null), CancellationToken.None);
        Assert.IsTrue(result.Success);
        Assert.AreEqual(1, result.CompletedProjects);
        Assert.AreEqual(expectedScope, result.RequestedScope);
        Assert.AreEqual(expectedScope, result.ActualScope);
    }

    [TestMethod]
    public async Task GetDiagnostics_DefaultSeverityFloorIncludesDeterministicInfoAsync()
    {
        using var workspace = new AdhocWorkspace();
        var project = CreateDiagnosticProject(workspace, analyzer: null, escalateWarningToError: false);
        var solution = project.Solution.WithDocumentText(project.DocumentIds.Single(),
            SourceText.From("internal sealed class Probe { private int unused; }"))
            .WithProjectCompilationOptions(project.Id, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
                .WithSpecificDiagnosticOptions(new Dictionary<string, ReportDiagnostic> { ["CS0169"] = ReportDiagnostic.Info }));
        Assert.IsTrue(workspace.TryApplyChanges(solution));
        var manager = new VersionedWorkspaceManager("info-floor", workspace.CurrentSolution, 1);
        using var cache = new CompilationCache(manager);
        var service = new DiagnosticQueryService(manager, cache);
        var result = await service.GetDiagnosticsAsync(manager.WorkspaceId,
            new DiagnosticQueryFilters(null, null, null, null), CancellationToken.None);
        Assert.AreEqual(1, result.TotalInfo);
        var info = result.CompilerDiagnostics.Single(diagnostic => diagnostic.Id == "CS0169");
        Assert.AreEqual("Info", info.Severity);
        var warningFloor = await service.GetDiagnosticsAsync(manager.WorkspaceId,
            new DiagnosticQueryFilters(null, null, "Warning", null), CancellationToken.None);
        Assert.AreEqual(1, warningFloor.TotalInfo);
        Assert.IsFalse(warningFloor.CompilerDiagnostics.Any(diagnostic => diagnostic.Id == "CS0169"));
    }

    /// <summary>
    /// unknown-projectname-silently-empty: <c>project_diagnostics</c> must reject a non-blank
    /// <c>projectName</c> that matches no loaded project with the compile_check InvalidArgument
    /// envelope instead of returning all-zero totals, while a blank filter still scans the
    /// whole solution.
    /// </summary>
    [TestMethod]
    public async Task ProjectDiagnostics_Tool_WithUnknownProject_ReturnsInvalidArgumentEnvelopeAsync()
    {
        using var workspace = new AdhocWorkspace();
        var project = CreateDiagnosticProject(workspace, analyzer: null, escalateWarningToError: false);
        var solution = project.Solution.WithDocumentText(project.DocumentIds.Single(),
            SourceText.From("internal sealed class Probe { private int unused; }"));
        Assert.IsTrue(workspace.TryApplyChanges(solution));
        var manager = new VersionedWorkspaceManager("unknown-project", workspace.CurrentSolution, 1);
        using var cache = new CompilationCache(manager);
        var service = new DiagnosticService(manager, cache,
            new CodeFixProviderRegistry(NullLogger<CodeFixProviderRegistry>.Instance));
        var gate = new PassThroughWorkspaceExecutionGate();

        var json = await ToolExecutionTestHarness.RunAsync(
            "project_diagnostics",
            () => AnalysisTools.GetProjectDiagnostics(gate, service, manager.WorkspaceId,
                projectName: "DoesNotExist", ct: CancellationToken.None));

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.IsTrue(root.TryGetProperty("error", out var errorProp),
            $"Expected structured error envelope. Actual: {json}");
        Assert.IsTrue(errorProp.GetBoolean());
        Assert.AreEqual("InvalidArgument", root.GetProperty("category").GetString());
        Assert.AreEqual("project_diagnostics", root.GetProperty("tool").GetString());
        var message = root.GetProperty("message").GetString() ?? string.Empty;
        StringAssert.Contains(message, "projectName");
        StringAssert.Contains(message, "workspace_status");
        Assert.IsFalse(message.Contains("DoesNotExist", StringComparison.Ordinal));

        var whole = await service.GetDiagnosticsAsync(manager.WorkspaceId, null, null, null, null, CancellationToken.None);
        var blank = await service.GetDiagnosticsAsync(manager.WorkspaceId, " ", null, null, null, CancellationToken.None);
        Assert.IsTrue(whole.TotalWarnings > 0, "Fixture must produce a warning so blank-vs-whole is meaningful.");
        Assert.AreEqual(whole.TotalWarnings, blank.TotalWarnings);
        Assert.AreEqual(whole.CompilerDiagnostics.Count, blank.CompilerDiagnostics.Count);
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public async Task DiagnosticDetails_ResolvesExactListedGeneratorLocationAsync(bool warmWholeSolutionCache, bool externalLocation)
    {
        using var workspace = new AdhocWorkspace();
        var project = CreateDiagnosticProjectWithReference(workspace, new LocationGeneratorReference(externalLocation),
            escalateWarningToError: false, diagnosticId: "MCP002");
        var manager = new VersionedWorkspaceManager("generator-lookup", project.Solution, 1);
        using var cache = new CompilationCache(manager);
        var service = new DiagnosticService(manager, cache,
            new CodeFixProviderRegistry(NullLogger<CodeFixProviderRegistry>.Instance));
        var gate = new PassThroughWorkspaceExecutionGate();
        var json = await AnalysisTools.GetProjectDiagnostics(gate, service, manager.WorkspaceId,
            projectName: warmWholeSolutionCache ? null : project.Name,
            diagnosticId: "MCP002", ct: CancellationToken.None);
        using var listed = JsonDocument.Parse(json);
        var diagnostic = listed.RootElement.GetProperty("compilerDiagnostics").EnumerateArray().Single();
        var diagnosticLocation = diagnostic.GetProperty("location");
        var path = diagnosticLocation.GetProperty("filePath").GetString()!;
        var line = diagnosticLocation.GetProperty("startLine").GetInt32();
        var column = diagnosticLocation.GetProperty("startColumn").GetInt32();
        await using var session = await McpRootsTestServerFactory.CreateWithSanctionedRootAsync(
            Path.GetDirectoryName(path)!, CancellationToken.None);
        var detailJson = await AnalysisTools.GetDiagnosticDetails(session.Server, gate, service,
            manager.WorkspaceId, diagnostic.GetProperty("id").GetString()!, path,
            line: line, column: column, ct: CancellationToken.None);
        using var details = JsonDocument.Parse(detailJson);
        Assert.IsTrue(JsonElement.DeepEquals(diagnostic, details.RootElement.GetProperty("diagnostic")));

        var missingJson = await AnalysisTools.GetDiagnosticDetails(session.Server, gate, service,
            manager.WorkspaceId, "MCP002", path, line: line, column: column + 1, ct: CancellationToken.None);
        using var missing = JsonDocument.Parse(missingJson);
        Assert.IsFalse(missing.RootElement.GetProperty("found").GetBoolean());

        // A miss performs a full scan. Its cache must also retain generator diagnostics.
        var lookup = new DiagnosticDocumentLookup(cache);
        var miss = await lookup.FindAsync(manager.WorkspaceId, project.Solution,
            new DiagnosticLookupTarget("MCP002", path, line, column + 1), cachedDiagnostics: null,
            CancellationToken.None);
        Assert.IsNull(miss.Diagnostic);
        Assert.IsNotNull(miss.FullScanDiagnostics);
        Assert.AreEqual(1, miss.FullScanDiagnostics.Count(item => item.Id == "MCP002"));
        Assert.AreEqual(!externalLocation, miss.FullScanDiagnostics.Single(item => item.Id == "MCP002").Location.IsInSource);
        var afterMiss = await service.GetDiagnosticDetailsAsync(manager.WorkspaceId, "MCP002", path, line, column, CancellationToken.None);
        Assert.IsNotNull(afterMiss);
        Assert.AreEqual("MCP002", afterMiss.Diagnostic.Id);
    }

    private sealed class LocationGeneratorReference(bool externalLocation) : AnalyzerReference
    {
        public override string FullPath => string.Empty;
        public override object Id => typeof(LocationGeneratorReference);
        public override ImmutableArray<DiagnosticAnalyzer> GetAnalyzers(string language) => [];
        public override ImmutableArray<DiagnosticAnalyzer> GetAnalyzersForAllLanguages() => [];
        public override ImmutableArray<ISourceGenerator> GetGenerators(string language) =>
            language == LanguageNames.CSharp ? [new LocationDiagnosticGenerator(externalLocation).AsSourceGenerator()] : [];
    }

    private sealed class LocationDiagnosticGenerator(bool externalLocation) : IIncrementalGenerator
    {
        public void Initialize(IncrementalGeneratorInitializationContext context)
        {
            context.RegisterSourceOutput(context.CompilationProvider, (output, compilation) =>
            {
                var tree = compilation.SyntaxTrees.Single();
                var location = tree.GetRoot(output.CancellationToken).GetLocation();
                if (externalLocation)
                {
                    location = Location.Create(tree.FilePath, location.SourceSpan, location.GetLineSpan().Span);
                }
                output.ReportDiagnostic(Diagnostic.Create(new DiagnosticDescriptor("MCP002",
                    "Generator location probe", "Generator location probe", "Testing",
                    DiagnosticSeverity.Info, isEnabledByDefault: true), location));
            });
        }
    }

    [TestMethod]
    public async Task GetDiagnosticsAsync_ErrorOnlyHonorsAnalyzerConfigEscalation()
    {
        using var workspace = new AdhocWorkspace();
        var project = CreateDiagnosticProject(
            workspace,
            new ConfigurableWarningAnalyzer(),
            escalateWarningToError: true);
        var workspaceManager = new VersionedWorkspaceManager("configured-analyzer", project.Solution, 1);
        var compilationCache = new AdhocCompilationCache();
        var service = new DiagnosticQueryService(workspaceManager, compilationCache);

        var result = await service.GetDiagnosticsAsync(
            workspaceManager.WorkspaceId,
            new DiagnosticQueryFilters(null, null, "Error", null),
            CancellationToken.None);

        Assert.HasCount(1, result.AnalyzerDiagnostics);
        var diagnostic = result.AnalyzerDiagnostics.Single();
        Assert.AreEqual(ConfigurableDiagnosticId, diagnostic.Id);
        Assert.AreEqual("Error", diagnostic.Severity);
        Assert.AreEqual(1, result.AnalyzerErrors);
        Assert.AreEqual(1, result.TotalErrors);
        Assert.AreEqual(1, compilationCache.AnalyzerCompilationRequestCount);
    }

    [TestMethod]
    public async Task GetDiagnosticsAsync_ErrorOnlySkipsAnalyzerWhenConfigurationProvesNoError()
    {
        using var workspace = new AdhocWorkspace();
        var project = CreateDiagnosticProject(
            workspace,
            new ConfigurableWarningAnalyzer(),
            escalateWarningToError: false);
        var workspaceManager = new VersionedWorkspaceManager("warning-analyzer", project.Solution, 1);
        var compilationCache = new AdhocCompilationCache();
        var service = new DiagnosticQueryService(workspaceManager, compilationCache);

        var result = await service.GetDiagnosticsAsync(
            workspaceManager.WorkspaceId,
            new DiagnosticQueryFilters(null, null, "Error", null),
            CancellationToken.None);

        Assert.HasCount(0, result.AnalyzerDiagnostics);
        Assert.AreEqual(0, result.AnalyzerErrors);
        Assert.AreEqual(0, compilationCache.AnalyzerCompilationRequestCount,
            "An Error-only query must retain the analyzer-pass fast path when effective configuration proves no analyzer can report Error.");
    }

    [TestMethod]
    public async Task GetDiagnosticsAsync_ErrorOnlyRecoversFromAnalyzerReferenceProbeFailure()
    {
        var analyzerReference = new ThrowOnceAnalyzerReference(
            new ConfigurableWarningAnalyzer(),
            new InvalidOperationException(ProbeFailureSecret));

        await AssertProbeFailureRunsAnalyzerPassAsync(
            analyzerReference,
            ConfigurableDiagnosticId);
    }

    [TestMethod]
    public async Task GetDiagnosticsAsync_ErrorOnlyRecoversFromDescriptorProbeFailure()
    {
        var analyzerReference = new InMemoryAnalyzerReference(
            new ThrowOnceSupportedDiagnosticsAnalyzer());

        await AssertProbeFailureRunsAnalyzerPassAsync(
            analyzerReference,
            DescriptorFailureDiagnosticId);
    }

    [TestMethod]
    public async Task GetDiagnosticsAsync_AnalyzerProbeCancellationPropagatesUnchanged()
    {
        using var cancellation = new CancellationTokenSource();
        var expected = new OperationCanceledException(cancellation.Token);
        using var workspace = new AdhocWorkspace();
        var project = CreateDiagnosticProjectWithReference(
            workspace,
            new AlwaysThrowingAnalyzerReference(expected),
            escalateWarningToError: false,
            ConfigurableDiagnosticId);
        var workspaceManager = new VersionedWorkspaceManager(
            "cancelled-analyzer-probe",
            project.Solution,
            1);
        var reporter = new RecordingUnexpectedExceptionReporter();
        var service = new DiagnosticQueryService(
            workspaceManager,
            new AdhocCompilationCache(),
            reporter);

        var actual = await Assert.ThrowsExactlyAsync<OperationCanceledException>(() =>
            service.GetDiagnosticsAsync(
                workspaceManager.WorkspaceId,
                new DiagnosticQueryFilters(null, null, "Error", null),
                cancellation.Token));

        Assert.AreSame(expected, actual);
        Assert.HasCount(0, reporter.Reports);
    }

    [TestMethod]
    public void GetEffectiveReportDiagnostic_HonorsConfigurationPrecedence()
    {
        var syntaxTree = CSharpSyntaxTree.ParseText("internal sealed class Probe { }");
        EffectiveSeverityCase[] cases =
        [
            new(
                "syntax-tree option",
                Tree: ReportDiagnostic.Error,
                Global: ReportDiagnostic.Suppress,
                Specific: ReportDiagnostic.Warn,
                General: ReportDiagnostic.Error,
                Default: DiagnosticSeverity.Warning,
                EnabledByDefault: true,
                Expected: ReportDiagnostic.Error),
            new(
                "global analyzer-config option",
                Tree: null,
                Global: ReportDiagnostic.Error,
                Specific: ReportDiagnostic.Suppress,
                General: ReportDiagnostic.Default,
                Default: DiagnosticSeverity.Warning,
                EnabledByDefault: true,
                Expected: ReportDiagnostic.Error),
            new(
                "command-line specific option",
                Tree: null,
                Global: null,
                Specific: ReportDiagnostic.Error,
                General: ReportDiagnostic.Default,
                Default: DiagnosticSeverity.Warning,
                EnabledByDefault: true,
                Expected: ReportDiagnostic.Error),
            new(
                "disabled-by-default descriptor",
                Tree: null,
                Global: null,
                Specific: null,
                General: ReportDiagnostic.Error,
                Default: DiagnosticSeverity.Warning,
                EnabledByDefault: false,
                Expected: ReportDiagnostic.Suppress),
            new(
                "general warning escalation",
                Tree: null,
                Global: null,
                Specific: null,
                General: ReportDiagnostic.Error,
                Default: DiagnosticSeverity.Warning,
                EnabledByDefault: true,
                Expected: ReportDiagnostic.Error),
            new(
                "descriptor default",
                Tree: null,
                Global: null,
                Specific: null,
                General: ReportDiagnostic.Default,
                Default: DiagnosticSeverity.Info,
                EnabledByDefault: true,
                Expected: ReportDiagnostic.Info),
        ];

        foreach (var testCase in cases)
        {
            var specificOptions = testCase.Specific is { } specific
                ? ImmutableDictionary<string, ReportDiagnostic>.Empty.Add(
                    ConfigurableDiagnosticId,
                    specific)
                : ImmutableDictionary<string, ReportDiagnostic>.Empty;
            var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
                .WithGeneralDiagnosticOption(testCase.General)
                .WithSpecificDiagnosticOptions(specificOptions)
                .WithSyntaxTreeOptionsProvider(
                    new FixedSyntaxTreeOptionsProvider(testCase.Tree, testCase.Global));
            var descriptor = new DiagnosticDescriptor(
                ConfigurableDiagnosticId,
                "Configurable diagnostic",
                "Configurable diagnostic",
                "Testing",
                testCase.Default,
                testCase.EnabledByDefault);

            var actual = DiagnosticSeverityPolicy.GetEffectiveReportDiagnostic(
                descriptor,
                options,
                syntaxTree,
                CancellationToken.None);

            Assert.AreEqual(testCase.Expected, actual, testCase.Name);
        }
    }

    [TestMethod]
    public async Task GetDiagnosticsAsync_ProjectsCompilerGeneratorAndAnalyzerDiagnosticsConsistently()
    {
        using var workspace = new AdhocWorkspace();
        var project = CreateDiagnosticProject(
            workspace,
            new ConfigurableWarningAnalyzer(),
            escalateWarningToError: true);
        var documentId = project.DocumentIds.Single();
        var solution = project.Solution.WithDocumentText(
            documentId,
            SourceText.From("internal sealed class Probe : MissingType { }"));
        Assert.IsTrue(workspace.TryApplyChanges(solution));
        project = workspace.CurrentSolution.GetProject(project.Id)!;

        var generatorDescriptor = new DiagnosticDescriptor(
            GeneratorDiagnosticId,
            "Generator warning",
            "Generator warning",
            "Testing",
            DiagnosticSeverity.Warning,
            isEnabledByDefault: true);
        var workspaceManager = new VersionedWorkspaceManager(
            "diagnostic-projection",
            project.Solution,
            1);
        var service = new DiagnosticQueryService(
            workspaceManager,
            new AdhocCompilationCache([Diagnostic.Create(generatorDescriptor, Location.None)]));
        DiagnosticProjectionCase[] cases =
        [
            new("Info", ["CS0246", GeneratorDiagnosticId], [ConfigurableDiagnosticId]),
            new("Error", ["CS0246"], [ConfigurableDiagnosticId]),
        ];

        foreach (var testCase in cases)
        {
            var result = await service.GetDiagnosticsAsync(
                workspaceManager.WorkspaceId,
                new DiagnosticQueryFilters(null, null, testCase.Severity, null),
                CancellationToken.None);

            CollectionAssert.AreEquivalent(
                testCase.CompilerIds,
                result.CompilerDiagnostics.Select(diagnostic => diagnostic.Id).ToArray(),
                testCase.Severity);
            CollectionAssert.AreEquivalent(
                testCase.AnalyzerIds,
                result.AnalyzerDiagnostics.Select(diagnostic => diagnostic.Id).ToArray(),
                testCase.Severity);
            Assert.AreEqual(2, result.TotalErrors, testCase.Severity);
            Assert.AreEqual(1, result.TotalWarnings, testCase.Severity);
            Assert.AreEqual(1, result.CompilerErrors, testCase.Severity);
            Assert.AreEqual(1, result.AnalyzerErrors, testCase.Severity);
        }
    }


    [TestMethod]
    [DataRow(null, null)]
    [DataRow("Info", "cs0246")]
    [DataRow("Error", "rmcptest001")]
    [DataRow("Warning", "rmcpgen001")]
    [DataRow("Error", "rmcpgen001")]
    [DataRow("Error", "load001")]
    [DataRow(null, "Absent")]
    public async Task GetDiagnosticsAsync_DiagnosticIdNarrowsAllBucketsWithoutChangingTotals(
        string? severity, string? diagnosticId)
    {
        using var workspace = new AdhocWorkspace();
        var project = CreateDiagnosticProject(workspace, new ConfigurableWarningAnalyzer(), escalateWarningToError: true);
        var document = project.Documents.Single();
        var path = document.FilePath!;
        Assert.IsTrue(workspace.TryApplyChanges(project.Solution.WithDocumentText(
            document.Id, SourceText.From("internal sealed class Probe : MissingType { }"))));
        var current = workspace.CurrentSolution;
        var tree = await current.GetDocument(document.Id)!.GetSyntaxTreeAsync();
        Assert.IsNotNull(tree);
        var location = Location.Create(tree, new TextSpan(0, 1));
        var generatorRule = new DiagnosticDescriptor(
            GeneratorDiagnosticId, "Generator warning", "Generator warning", "Testing",
            DiagnosticSeverity.Warning, isEnabledByDefault: true);
        var manager = new VersionedWorkspaceManager("diagnostic-id-projection", current, 1)
        {
            WorkspaceDiagnostics =
            [
                new("LOAD001", "Workspace error", "Error", "Workspace", path, new(path, 1, 1, 1, 2, null, null)),
                new("LOAD002", "Workspace info", "Info", "Workspace", path, new(path, 1, 1, 1, 2, null, null)),
                new("LOAD003", "Unrelated file", "Warning", "Workspace", null),
            ],
        };
        var service = new DiagnosticQueryService(manager,
            new AdhocCompilationCache([Diagnostic.Create(generatorRule, location)]));
        var result = await service.GetDiagnosticsAsync(manager.WorkspaceId,
            new DiagnosticQueryFilters(project.Name, path, severity, diagnosticId), CancellationToken.None);

        var expectedCompilerIds = diagnosticId switch
        {
            null => new[] { "CS0246", GeneratorDiagnosticId },
            "cs0246" => ["CS0246"],
            "rmcpgen001" when severity == "Warning" => [GeneratorDiagnosticId],
            _ => [],
        };
        var expectedAnalyzerIds = diagnosticId is null or "rmcptest001" ? new[] { ConfigurableDiagnosticId } : [];
        var expectedWorkspaceIds = diagnosticId switch
        {
            null => new[] { "LOAD001", "LOAD002" },
            "load001" => ["LOAD001"],
            _ => [],
        };
        CollectionAssert.AreEqual(expectedWorkspaceIds, result.WorkspaceDiagnostics.Select(row => row.Id).ToArray());
        CollectionAssert.AreEqual(expectedCompilerIds, result.CompilerDiagnostics.Select(row => row.Id).ToArray());
        CollectionAssert.AreEqual(expectedAnalyzerIds, result.AnalyzerDiagnostics.Select(row => row.Id).ToArray());
        Assert.AreEqual((3, 1, 1, 1, 1, 1), (result.TotalErrors, result.TotalWarnings, result.TotalInfo,
            result.CompilerErrors, result.AnalyzerErrors, result.WorkspaceErrors));
    }

    [TestMethod]
    [DataRow("workspace001", 1)]
    [DataRow("CS0246", 0)]
    public async Task GetDiagnosticsAsync_CompilationMissRespectsIdFilter(string diagnosticId, int expectedRows)
    {
        var host = MefHostServices.Create(MefHostServices.DefaultAssemblies.Add(typeof(NoCompilationLanguageService).Assembly));
        using var workspace = new AdhocWorkspace(host);
        var project = workspace.AddProject("Unsupported", "NoCompilation");
        var manager = new VersionedWorkspaceManager("missing-compilation", workspace.CurrentSolution, 1);
        var service = new DiagnosticQueryService(manager, new AdhocCompilationCache());

        var result = await service.GetDiagnosticsAsync(manager.WorkspaceId,
            new DiagnosticQueryFilters(project.Name, null, "Error", diagnosticId), CancellationToken.None);

        Assert.HasCount(expectedRows, result.CompilerDiagnostics);
        Assert.IsTrue(result.CompilerDiagnostics.All(row => row.Id == "WORKSPACE001"));
        Assert.AreEqual(1, result.CompilerErrors);
        Assert.AreEqual(1, result.TotalErrors);
    }

    [TestMethod]
    public async Task GetDiagnosticsAsync_OlderCompletionCannotReplaceNewerVersionCaches()
    {
        using var workspace = new AdhocWorkspace();
        var project = CreateDiagnosticProject(workspace, analyzer: null, escalateWarningToError: false);
        var workspaceManager = new VersionedWorkspaceManager("version-race", project.Solution, 1)
        {
            BlockedStatusRequestCount = 1,
        };
        var service = new DiagnosticQueryService(workspaceManager, new AdhocCompilationCache());
        var filters = new DiagnosticQueryFilters(null, null, "Error", null);

        var olderQuery = service.GetDiagnosticsAsync(
            workspaceManager.WorkspaceId,
            filters,
            CancellationToken.None);
        await workspaceManager.BlockedStatusRequestsStarted.WaitAsync(TimeSpan.FromSeconds(5));

        DiagnosticsResultDto newerResult;
        try
        {
            workspaceManager.Version = 2;
            newerResult = await service.GetDiagnosticsAsync(
                workspaceManager.WorkspaceId,
                filters,
                CancellationToken.None);
        }
        finally
        {
            workspaceManager.ReleaseBlockedStatusRequests();
        }

        await olderQuery;

        var cachedResult = await service.GetDiagnosticsAsync(
            workspaceManager.WorkspaceId,
            filters,
            CancellationToken.None);
        Assert.AreSame(newerResult, cachedResult,
            "A late version-1 completion must not evict the reusable version-2 result entry.");
        Assert.IsTrue(service.TryGetCachedDiagnostics(
            workspaceManager.WorkspaceId,
            version: 2,
            out _),
            "A late version-1 completion must not replace the version-2 raw diagnostic cache.");
    }

    [TestMethod]
    public async Task GetDiagnosticsAsync_ConcurrentDistinctFiltersKeepsResultCacheBounded()
    {
        using var workspace = new AdhocWorkspace();
        const int queryCount = 64;
        var workspaceManager = new VersionedWorkspaceManager(
            "concurrent-filter-cache",
            workspace.CurrentSolution,
            initialVersion: 1)
        {
            BlockedStatusRequestCount = queryCount,
        };
        var service = new DiagnosticQueryService(workspaceManager, new AdhocCompilationCache());
        var filters = Enumerable.Range(0, queryCount)
            .Select(index => new DiagnosticQueryFilters(
                Project: null,
                File: null,
                Severity: $"unsupported-{index}",
                DiagnosticId: null))
            .ToArray();

        var queries = filters
            .Select(filter => service.GetDiagnosticsAsync(
                workspaceManager.WorkspaceId,
                filter,
                CancellationToken.None))
            .ToArray();
        await workspaceManager.BlockedStatusRequestsStarted.WaitAsync(TimeSpan.FromSeconds(5));

        workspaceManager.ReleaseBlockedStatusRequests();
        var queryResults = await Task.WhenAll(queries);

        var cachedResults = filters
            .Select((filter, index) => new
            {
                Filter = filter,
                Original = queryResults[index],
            })
            .Where(candidate => ReferenceEquals(
                candidate.Original,
                service.GetCachedResult(
                    workspaceManager.WorkspaceId,
                    version: 1,
                    candidate.Filter)))
            .ToArray();
        Assert.HasCount(8, cachedResults,
            "A synchronized burst of distinct filters must not exceed the per-workspace cache cap.");
        foreach (var cached in cachedResults)
        {
            var reused = await service.GetDiagnosticsAsync(
                workspaceManager.WorkspaceId,
                cached.Filter,
                CancellationToken.None);
            Assert.AreSame(cached.Original, reused,
                "Every retained completed result must remain reusable by its exact filter.");
        }
    }

    private static async Task AssertProbeFailureRunsAnalyzerPassAsync(
        AnalyzerReference analyzerReference,
        string expectedDiagnosticId)
    {
        using var workspace = new AdhocWorkspace();
        var project = CreateDiagnosticProjectWithReference(
            workspace,
            analyzerReference,
            escalateWarningToError: true,
            expectedDiagnosticId);
        var workspaceManager = new VersionedWorkspaceManager(
            "hostile-analyzer-probe",
            project.Solution,
            1);
        var compilationCache = new AdhocCompilationCache();
        var reporter = new RecordingUnexpectedExceptionReporter();
        var service = new DiagnosticQueryService(
            workspaceManager,
            compilationCache,
            reporter);

        var result = await service.GetDiagnosticsAsync(
            workspaceManager.WorkspaceId,
            new DiagnosticQueryFilters(null, null, "Error", null),
            CancellationToken.None);

        Assert.AreEqual(1, compilationCache.AnalyzerCompilationRequestCount,
            "An unknown descriptor probe must conservatively run the analyzer pass.");
        Assert.HasCount(1, result.AnalyzerDiagnostics);
        Assert.AreEqual(expectedDiagnosticId, result.AnalyzerDiagnostics.Single().Id);
        Assert.IsFalse(result.AnalyzerDiagnostics.Any(diagnostic =>
            diagnostic.Message.Contains(ProbeFailureSecret, StringComparison.Ordinal)));
        Assert.HasCount(1, reporter.Reports);
        Assert.AreEqual(UnexpectedExceptionCategory.AnalyzerLoad, reporter.Reports[0].Category);
        Assert.AreEqual("diagnostic-probe-1", reporter.LastDetails?.Public.CorrelationId);
    }

    private static Project CreateDiagnosticProject(
        AdhocWorkspace workspace,
        DiagnosticAnalyzer? analyzer,
        bool escalateWarningToError,
        string diagnosticId = ConfigurableDiagnosticId)
    {
        var projectDirectory = Path.Combine(
            Path.GetTempPath(),
            "roslyn-mcp-tests",
            "diagnostic-query");
        var projectId = ProjectId.CreateNewId();
        var solution = workspace.CurrentSolution
            .AddProject(ProjectInfo.Create(
                projectId,
                VersionStamp.Create(),
                "DiagnosticQueryProject",
                "DiagnosticQueryProject",
                LanguageNames.CSharp,
                compilationOptions: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary),
                metadataReferences:
                [
                    MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
                ]))
            .AddDocument(
                DocumentId.CreateNewId(projectId),
                "Probe.cs",
                SourceText.From("internal sealed class Probe { }"),
                filePath: Path.Combine(projectDirectory, "Probe.cs"));

        if (analyzer is not null)
        {
            solution = solution.AddAnalyzerReference(
                projectId,
                new InMemoryAnalyzerReference(analyzer));
        }

        if (escalateWarningToError)
        {
            solution = solution.AddAnalyzerConfigDocument(
                DocumentId.CreateNewId(projectId),
                ".editorconfig",
                SourceText.From($$"""
                    root = true

                    [*.cs]
                    dotnet_diagnostic.{{diagnosticId}}.severity = error
                    """),
                filePath: Path.Combine(projectDirectory, ".editorconfig"));
        }

        Assert.IsTrue(workspace.TryApplyChanges(solution));
        return workspace.CurrentSolution.GetProject(projectId)!;
    }

    private static Project CreateDiagnosticProjectWithReference(
        AdhocWorkspace workspace,
        AnalyzerReference analyzerReference,
        bool escalateWarningToError,
        string diagnosticId)
    {
        var project = CreateDiagnosticProject(
            workspace,
            analyzer: null,
            escalateWarningToError,
            diagnosticId);
        var solution = project.Solution.AddAnalyzerReference(project.Id, analyzerReference);
        Assert.IsTrue(workspace.TryApplyChanges(solution));
        return workspace.CurrentSolution.GetProject(project.Id)!;
    }

    [DiagnosticAnalyzer(LanguageNames.CSharp)]
    internal sealed class FixAllSentinelAnalyzer(bool requiresAdditionalFile, string variableName) : DiagnosticAnalyzer
    {
        private static readonly DiagnosticDescriptor Rule = new(FixAllDiagnosticId, "Sentinel variable",
            "Sentinel variable", "Testing", DiagnosticSeverity.Warning, isEnabledByDefault: true);

        public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [Rule];

        public override void Initialize(AnalysisContext context)
        {
            context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
            context.EnableConcurrentExecution();
            context.RegisterSyntaxNodeAction(nodeContext =>
            {
                var variable = (VariableDeclaratorSyntax)nodeContext.Node;
                if (variable.Identifier.ValueText != variableName)
                    return;
                if (requiresAdditionalFile && !nodeContext.Options.AdditionalFiles.Any(file =>
                    file.GetText(nodeContext.CancellationToken)?.ToString() == Path.GetFileName(variable.SyntaxTree.FilePath)))
                    return;
                nodeContext.ReportDiagnostic(Diagnostic.Create(Rule, variable.Identifier.GetLocation()));
            }, SyntaxKind.VariableDeclarator);
        }
    }

    [DiagnosticAnalyzer(LanguageNames.CSharp)]
    private sealed class ConfigurableWarningAnalyzer : DiagnosticAnalyzer
    {
        private static readonly DiagnosticDescriptor Rule = new(
            ConfigurableDiagnosticId,
            "Configurable warning",
            "Configurable warning",
            "Testing",
            DiagnosticSeverity.Warning,
            isEnabledByDefault: true);

        public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [Rule];

        public override void Initialize(AnalysisContext context)
        {
            context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
            context.EnableConcurrentExecution();
            context.RegisterSyntaxTreeAction(static syntaxContext =>
            {
                var root = syntaxContext.Tree.GetRoot(syntaxContext.CancellationToken);
                syntaxContext.ReportDiagnostic(Diagnostic.Create(Rule, root.GetLocation()));
            });
        }
    }

    internal sealed class InMemoryAnalyzerReference(DiagnosticAnalyzer analyzer) : AnalyzerReference
    {
        public override string Display => "In-memory diagnostic query analyzer";

        public override string FullPath => string.Empty;

        public override object Id => analyzer.GetType();

        public override ImmutableArray<DiagnosticAnalyzer> GetAnalyzers(string language) =>
            language == LanguageNames.CSharp ? [analyzer] : [];

        public override ImmutableArray<DiagnosticAnalyzer> GetAnalyzersForAllLanguages() => [analyzer];

        public override ImmutableArray<ISourceGenerator> GetGenerators(string language) => [];
    }

    private sealed class ThrowOnceAnalyzerReference(
        DiagnosticAnalyzer analyzer,
        Exception failure) : AnalyzerReference
    {
        private int _requestCount;

        public override string Display => "Throw-once diagnostic query analyzer";

        public override string FullPath => string.Empty;

        public override object Id => GetType();

        public override ImmutableArray<DiagnosticAnalyzer> GetAnalyzers(string language)
        {
            if (Interlocked.Increment(ref _requestCount) == 1)
            {
                throw failure;
            }

            return language == LanguageNames.CSharp ? [analyzer] : [];
        }

        public override ImmutableArray<DiagnosticAnalyzer> GetAnalyzersForAllLanguages() => [analyzer];

        public override ImmutableArray<ISourceGenerator> GetGenerators(string language) => [];
    }

    private sealed class AlwaysThrowingAnalyzerReference(Exception failure) : AnalyzerReference
    {
        public override string Display => "Always-throwing diagnostic query analyzer";

        public override string FullPath => string.Empty;

        public override object Id => GetType();

        public override ImmutableArray<DiagnosticAnalyzer> GetAnalyzers(string language) =>
            throw failure;

        public override ImmutableArray<DiagnosticAnalyzer> GetAnalyzersForAllLanguages() => [];

        public override ImmutableArray<ISourceGenerator> GetGenerators(string language) => [];
    }

    [DiagnosticAnalyzer(LanguageNames.CSharp)]
    private sealed class ThrowOnceSupportedDiagnosticsAnalyzer : DiagnosticAnalyzer
    {
        private static readonly DiagnosticDescriptor Rule = new(
            DescriptorFailureDiagnosticId,
            "Configurable warning",
            "Configurable warning",
            "Testing",
            DiagnosticSeverity.Warning,
            isEnabledByDefault: true);

        private int _requestCount;

        public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
            Interlocked.Increment(ref _requestCount) == 1
                ? throw new InvalidOperationException(ProbeFailureSecret)
                : [Rule];

        public override void Initialize(AnalysisContext context)
        {
            context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
            context.EnableConcurrentExecution();
            context.RegisterSyntaxTreeAction(static syntaxContext =>
            {
                var root = syntaxContext.Tree.GetRoot(syntaxContext.CancellationToken);
                syntaxContext.ReportDiagnostic(Diagnostic.Create(Rule, root.GetLocation()));
            });
        }
    }

    private sealed class RecordingUnexpectedExceptionReporter : IUnexpectedExceptionReporter
    {
        public List<(Exception Exception, UnexpectedExceptionCategory Category)> Reports { get; } = [];

        public UnexpectedExceptionDetails? LastDetails { get; private set; }

        public UnexpectedExceptionDetails ReportUnexpected(
            Exception exception,
            UnexpectedExceptionCategory category)
        {
            Reports.Add((exception, category));
            LastDetails = PublicExceptionDetailPolicy.ProjectUnexpected(
                exception,
                $"diagnostic-probe-{Reports.Count}");
            return LastDetails;
        }
    }

    private sealed class FixedSyntaxTreeOptionsProvider(
        ReportDiagnostic? treeSeverity,
        ReportDiagnostic? globalSeverity) : SyntaxTreeOptionsProvider
    {
        public override GeneratedKind IsGenerated(
            SyntaxTree tree,
            CancellationToken cancellationToken) => GeneratedKind.Unknown;

        public override bool TryGetDiagnosticValue(
            SyntaxTree tree,
            string diagnosticId,
            CancellationToken cancellationToken,
            out ReportDiagnostic severity)
        {
            severity = treeSeverity ?? ReportDiagnostic.Default;
            return treeSeverity.HasValue;
        }

        public override bool TryGetGlobalDiagnosticValue(
            string diagnosticId,
            CancellationToken cancellationToken,
            out ReportDiagnostic severity)
        {
            severity = globalSeverity ?? ReportDiagnostic.Default;
            return globalSeverity.HasValue;
        }
    }

    private sealed class AdhocCompilationCache(
        ImmutableArray<Diagnostic> generatorDiagnostics = default) : ICompilationCache
    {
        public int AnalyzerCompilationRequestCount { get; private set; }

        public Task<Compilation?> GetCompilationAsync(
            string workspaceId,
            Project project,
            CancellationToken ct) => project.GetCompilationAsync(ct);

        public async Task<CompilationSnapshot?> GetCompilationSnapshotAsync(
            string workspaceId,
            Project project,
            CancellationToken ct)
        {
            var compilation = await project.GetCompilationAsync(ct).ConfigureAwait(false);
            return compilation is null
                ? null
                : new CompilationSnapshot(
                    compilation,
                    generatorDiagnostics.IsDefault ? [] : generatorDiagnostics);
        }

        public async Task<CompilationWithAnalyzers?> GetCompilationWithAnalyzersAsync(
            string workspaceId,
            Project project,
            CancellationToken ct)
        {
            AnalyzerCompilationRequestCount++;
            var compilation = await project.GetCompilationAsync(ct).ConfigureAwait(false);
            if (compilation is null)
            {
                return null;
            }

            var analyzers = project.AnalyzerReferences
                .SelectMany(reference => reference.GetAnalyzers(project.Language))
                .ToImmutableArray();
            return analyzers.IsEmpty
                ? null
                : compilation.WithAnalyzers(
                    analyzers,
                    new CompilationWithAnalyzersOptions(
                        project.AnalyzerOptions,
                        onAnalyzerException: null,
                        concurrentAnalysis: true,
                        logAnalyzerExecutionTime: false,
                        reportSuppressedDiagnostics: false));
        }

        public bool IsLiveSolution(string workspaceId, Solution solution) => true;

        public void Invalidate(string workspaceId)
        {
        }
    }

    private sealed class VersionedWorkspaceManager(
        string workspaceId,
        Solution solution,
        int initialVersion) : IWorkspaceManager
    {
        private readonly TaskCompletionSource _blockedStatusRequestsStarted =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _releaseBlockedStatusRequests =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _statusRequestCount;

        public string WorkspaceId { get; } = workspaceId;
        public Solution Solution { get; private set; } = solution;
        public int Version { get; set; } = initialVersion;
        public IReadOnlyList<DiagnosticDto> WorkspaceDiagnostics { get; init; } = [];
        public int BlockedStatusRequestCount { get; init; }
        public Task BlockedStatusRequestsStarted => _blockedStatusRequestsStarted.Task;

        public event Action<string>? WorkspaceClosed
        {
            add { }
            remove { }
        }

        public event Action<string>? WorkspaceReloaded
        {
            add { }
            remove { }
        }

        public void ReleaseBlockedStatusRequests() =>
            _releaseBlockedStatusRequests.TrySetResult();

        public int GetCurrentVersion(string workspaceId) => Version;

        public Solution GetCurrentSolution(string workspaceId) => Solution;

        public WorkspaceStatusDto GetStatus(string workspaceId) => CreateStatus();

        public async Task<WorkspaceStatusDto> GetStatusAsync(
            string workspaceId,
            CancellationToken cancellationToken = default)
        {
            if (BlockedStatusRequestCount > 0)
            {
                var requestNumber = Interlocked.Increment(ref _statusRequestCount);
                if (requestNumber == BlockedStatusRequestCount)
                {
                    _blockedStatusRequestsStarted.TrySetResult();
                }

                if (requestNumber <= BlockedStatusRequestCount)
                {
                    await _releaseBlockedStatusRequests.Task
                        .WaitAsync(cancellationToken)
                        .ConfigureAwait(false);
                }
            }

            return CreateStatus();
        }

        public bool ContainsWorkspace(string workspaceId) => workspaceId == WorkspaceId;

        public bool IsStale(string workspaceId) => false;

        public bool TryApplyChanges(string workspaceId, Solution newSolution)
        {
            Solution = newSolution;
            Version++;
            return true;
        }

        public void RestoreVersion(string workspaceId, int version) => Version = version;

        public Project? GetProject(string workspaceId, string projectNameOrPath) =>
            Solution.Projects.FirstOrDefault(project =>
                string.Equals(project.Name, projectNameOrPath, StringComparison.OrdinalIgnoreCase)
                || string.Equals(project.FilePath, projectNameOrPath, StringComparison.OrdinalIgnoreCase));

        public Task<WorkspaceStatusDto> LoadAsync(
            string path,
            EvictPolicy evictPolicy,
            CancellationToken ct) => throw new NotSupportedException();

        public Task<WorkspaceStatusDto> ReloadAsync(
            string workspaceId,
            CancellationToken ct) => throw new NotSupportedException();

        public bool Close(string workspaceId) => throw new NotSupportedException();

        public IReadOnlyList<WorkspaceStatusDto> ListWorkspaces() => [CreateStatus()];

        public ProjectGraphDto GetProjectGraph(string workspaceId) => throw new NotSupportedException();

        public Task<IReadOnlyList<GeneratedDocumentDto>> GetSourceGeneratedDocumentsAsync(
            string workspaceId,
            string? projectName,
            CancellationToken ct) => throw new NotSupportedException();

        public Task<string?> GetSourceTextAsync(
            string workspaceId,
            string filePath,
            CancellationToken ct) => throw new NotSupportedException();

        private WorkspaceStatusDto CreateStatus() => new(
            WorkspaceId,
            LoadedPath: null,
            Version,
            SnapshotToken: $"{WorkspaceId}:{Version}",
            DateTimeOffset.UtcNow,
            Solution.ProjectIds.Count,
            Solution.Projects.Sum(project => project.DocumentIds.Count),
            Projects: [],
            IsLoaded: true,
            IsStale: false,
            WorkspaceDiagnostics: WorkspaceDiagnostics,
            StaleReason: null,
            RestoreRequired: false,
            BuildRequired: false);
    }

    private sealed record EffectiveSeverityCase(
        string Name,
        ReportDiagnostic? Tree,
        ReportDiagnostic? Global,
        ReportDiagnostic? Specific,
        ReportDiagnostic General,
        DiagnosticSeverity Default,
        bool EnabledByDefault,
        ReportDiagnostic Expected);

    private sealed record DiagnosticProjectionCase(
        string Severity,
        string[] CompilerIds,
        string[] AnalyzerIds);
}
