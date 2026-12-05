using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Host.Mef;
using Microsoft.CodeAnalysis.Text;
using Microsoft.Extensions.Logging.Abstractions;
using RoslynMcp.Core.Models;
using RoslynMcp.Roslyn.Services;
using RoslynMcp.Tests.Helpers;

namespace RoslynMcp.Tests;

[TestClass]
public sealed class FixAllEquivalenceKeyIntegrationTests
{
    [TestMethod]
    [DataRow("document", "key")]
    [DataRow("project", "key")]
    [DataRow("solution", "key")]
    [DataRow("document", null)]
    [DataRow("project", null)]
    [DataRow("solution", null)]
    public async Task BatchFixer_UsesActualKeyAndVerifiesReduction(string scope, string? key)
    {
        using var fixture = new Fixture();
        var provider = new UnusedVariableProvider(key, mixedKeys: key is not null);
        var service = fixture.CreateService(provider);
        foreach (var project in fixture.Solution.Projects)
            _ = await fixture.Cache.GetCompilationAsync("fixture", project, CancellationToken.None);

        var preview = await service.PreviewFixAllAsync("fixture", "CS0168", scope,
            fixture.FirstDocument.FilePath, fixture.FirstDocument.Project.Name, CancellationToken.None);

        Assert.IsFalse(string.IsNullOrEmpty(preview.PreviewToken), preview.GuidanceMessage);
        var expected = key is null ? (scope == "solution" ? 6 : scope == "project" ? 4 : 2)
            : scope == "solution" ? 3 : scope == "project" ? 2 : 1;
        Assert.AreEqual(expected, preview.FixedCount);
        Assert.AreEqual(PreviewKind.FixAll, fixture.Store.PeekKind(preview.PreviewToken));
        Assert.IsNotNull(fixture.Store.PeekChangedPaths(preview.PreviewToken));
        var entry = fixture.Store.Retrieve(preview.PreviewToken);
        Assert.IsNotNull(entry);
        StringAssert.Contains(entry.Value.Description, $"{expected} occurrences");
        var actualBefore = await CountAsync(fixture.Solution);
        var actualAfter = await CountAsync(entry.Value.ModifiedSolution);
        Assert.AreEqual(expected, actualBefore - actualAfter);
        var firstText = (await entry.Value.ModifiedSolution.GetDocument(fixture.FirstDocument.Id)!.GetTextAsync()).ToString();
        Assert.DoesNotContain("int first;", firstText);
        if (key is not null)
        {
            StringAssert.Contains(firstText, "int other;");
            Assert.IsNotNull(preview.GuidanceMessage);
            StringAssert.Contains(preview.GuidanceMessage, "code_fix_preview");
        }
        else
            Assert.DoesNotContain("int other;", firstText);
        Assert.AreSame(fixture.Solution, fixture.Workspace.CurrentSolution);
        Assert.IsNotNull(fixture.Store.Retrieve(preview.PreviewToken));
        var cached = await fixture.Cache.GetCompilationAsync("fixture", fixture.FirstDocument.Project, CancellationToken.None);
        Assert.IsNotNull(cached);
        Assert.HasCount(4, cached.GetDiagnostics().Where(d => d.Id == "CS0168").ToArray());
    }

    [TestMethod]
    [DataRow("none")]
    [DataRow("noop")]
    [DataRow("no-reduction")]
    [DataRow("zero-reduction")]
    [DataRow("unchanged")]
    [DataRow("missing-document")]
    [DataRow("missing-other-document")]
    [DataRow("missing-other-project")]
    [DataRow("missing-project")]
    public async Task IneffectiveOrUnverifiableAction_DoesNotStorePreview(string behavior)
    {
        using var fixture = new Fixture();
        var service = fixture.CreateService(new UnusedVariableProvider("key", behavior: behavior));
        var preview = await service.PreviewFixAllAsync("fixture", "CS0168",
            behavior == "missing-other-project" ? "solution" : "project",
            null, fixture.FirstDocument.Project.Name, CancellationToken.None);
        Assert.AreEqual(0, preview.FixedCount);
        Assert.AreEqual(string.Empty, preview.PreviewToken);
        Assert.HasCount(0, preview.Changes);
        Assert.IsNotNull(preview.GuidanceMessage);
        StringAssert.Contains(preview.GuidanceMessage, "code_fix_preview");
        Assert.AreSame(fixture.Solution, fixture.Workspace.CurrentSolution);
    }

    [TestMethod]
    public async Task Cancellation_DoesNotProduceToken()
    {
        using var fixture = new Fixture();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var service = fixture.CreateService(new UnusedVariableProvider("key"));
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => service.PreviewFixAllAsync(
            "fixture", "CS0168", "solution", null, null, cancellation.Token));
    }

    [TestMethod]
    public async Task MissingInitialCompilation_FailsClosed()
    {
        using var fixture = new Fixture();
        var manager = new FailClosedWorkspaceManagerStub
        {
            GetCurrentSolutionHandler = _ => fixture.Solution,
            GetCurrentVersionHandler = _ => 1,
        };
        using var cache = new CompilationCache(manager, _ => Task.FromResult<Compilation?>(null), null);
        var service = new FixAllService(manager, fixture.Store, cache, null!,
            NullLogger<FixAllService>.Instance, [new UnusedVariableProvider("key")]);
        var preview = await service.PreviewFixAllAsync("fixture", "CS0168", "solution", null, null, CancellationToken.None);
        Assert.AreEqual(0, preview.FixedCount);
        Assert.AreEqual(string.Empty, preview.PreviewToken);
        StringAssert.Contains(preview.GuidanceMessage!, "compilation is unavailable");
    }

    [TestMethod]
    public async Task CandidateCollection_MissingOriginalCompilationIsUnavailable()
    {
        using var fixture = new Fixture();
        var solution = fixture.Solution.AddProject(ProjectId.CreateNewId(), "Unsupported", "Unsupported", "NoCompilation");
        var collector = new FixAllDiagnosticCollector(fixture.Cache);
        var context = new FixAllDiagnosticCollectionContext("fixture", solution, "CS0168",
            FixAllScope.Solution, fixture.FirstDocument, fixture.FirstDocument.Project, []);
        var result = await collector.CollectCandidateAsync(context, solution, CancellationToken.None);
        Assert.IsNull(result);
    }


    [TestMethod]
    [DataRow("project", 1)]
    [DataRow("solution", 2)]
    public async Task AnalyzerFixAll_RunsEachProjectsAnalyzerOnce(string scope, int expectedCount)
    {
        using var fixture = new Fixture(AnalyzerFixture.MultipleReferences);
        var projectName = scope == "project" ? fixture.FirstDocument.Project.Name : null;
        var expectedPaths = fixture.Solution.Projects.Take(expectedCount)
            .Select(project => project.Documents.First().FilePath!).ToArray();
        var before = await fixture.GetAnalyzerDiagnosticsAsync(projectName);
        AssertAnalyzerOccurrences(before, expectedPaths);

        var preview = await fixture.CreateService(new UnusedVariableProvider("key", diagnosticId: SentinelDiagnosticId))
            .PreviewFixAllAsync("fixture", SentinelDiagnosticId, scope, null, projectName, CancellationToken.None);

        Assert.AreEqual(expectedCount, preview.FixedCount, preview.GuidanceMessage);
        CollectionAssert.AreEquivalent(expectedPaths, preview.Changes.Select(change => change.FilePath).ToArray());
        var entry = fixture.Store.Retrieve(preview.PreviewToken);
        Assert.IsNotNull(entry);
        Assert.AreEqual(0, (await fixture.GetAnalyzerDiagnosticsAsync(projectName, entry.Value.ModifiedSolution)).Count);
        foreach (var document in fixture.Solution.Projects.SelectMany(project => project.Documents))
        {
            var candidateText = await entry.Value.ModifiedSolution.GetDocument(document.Id)!.GetTextAsync();
            var originalText = await document.GetTextAsync();
            if (expectedPaths.Contains(document.FilePath))
            {
                Assert.DoesNotContain("int first;", candidateText.ToString());
            }
            else
            {
                Assert.IsTrue(candidateText.ContentEquals(originalText), document.Name);
            }
        }
    }

    [TestMethod]
    public async Task AnalyzerFixAll_UsesProjectAdditionalFilesInBothPasses()
    {
        using var fixture = new Fixture(AnalyzerFixture.AdditionalFile);
        var selectedPath = fixture.FirstDocument.FilePath!;
        var before = await fixture.GetAnalyzerDiagnosticsAsync(fixture.FirstDocument.Project.Name);
        AssertAnalyzerOccurrences(before, [selectedPath]);

        var preview = await fixture.CreateService(new UnusedVariableProvider("key", diagnosticId: SentinelDiagnosticId))
            .PreviewFixAllAsync("fixture", SentinelDiagnosticId, "project", null, fixture.FirstDocument.Project.Name,
                CancellationToken.None);

        Assert.AreEqual(1, preview.FixedCount, preview.GuidanceMessage);
        Assert.AreEqual(selectedPath, preview.Changes.Single().FilePath);
        var entry = fixture.Store.Retrieve(preview.PreviewToken);
        Assert.IsNotNull(entry);
        Assert.AreEqual(0, (await fixture.GetAnalyzerDiagnosticsAsync(
            fixture.FirstDocument.Project.Name, entry.Value.ModifiedSolution)).Count);
        var control = fixture.FirstDocument.Project.Documents.Last();
        var controlText = await entry.Value.ModifiedSolution.GetDocument(control.Id)!.GetTextAsync();
        StringAssert.Contains(controlText.ToString(), "int first;");

        // A candidate retaining the selected occurrence must still use the project's options.
        var target = fixture.FirstDocument;
        var context = new FixAllDiagnosticCollectionContext("fixture", fixture.Solution, SentinelDiagnosticId,
            FixAllScope.Project, target, target.Project, []);
        var collected = await new FixAllDiagnosticCollector(fixture.Cache).CollectCandidateAsync(
            context, fixture.Solution, CancellationToken.None);
        Assert.IsNotNull(collected);
        var occurrence = collected.Single();
        Assert.AreEqual(target.Id, occurrence.Key.Id);
        Assert.AreEqual(SentinelDiagnosticId, occurrence.Value.Single().Id);
    }

    [TestMethod]
    public async Task AnalyzerFixAll_SourceOnlyPartialReportsTheResidualOccurrence()
    {
        using var fixture = new Fixture(AnalyzerFixture.Partial);
        var original = fixture.Solution;
        var project = fixture.FirstDocument.Project;
        var residual = project.Documents.Last();
        var before = await fixture.GetAnalyzerDiagnosticsAsync(project.Name);
        AssertAnalyzerOccurrences(before, [fixture.FirstDocument.FilePath!, residual.FilePath!]);

        var preview = await fixture.CreateService(new UnusedVariableProvider("key", behavior: "partial", diagnosticId: SentinelDiagnosticId))
            .PreviewFixAllAsync("fixture", SentinelDiagnosticId, "project", null, project.Name, CancellationToken.None);

        Assert.AreEqual(1, preview.FixedCount, preview.GuidanceMessage);
        Assert.IsNotNull(preview.GuidanceMessage);
        StringAssert.Contains(preview.GuidanceMessage, $"Fixed 1 of 2 occurrence(s) of '{SentinelDiagnosticId}'; 1 remain.");
        Assert.AreEqual(fixture.FirstDocument.FilePath, preview.Changes.Single().FilePath);
        Assert.AreSame(original, fixture.Solution);
        var entry = fixture.Store.Retrieve(preview.PreviewToken);
        Assert.IsNotNull(entry);
        var candidate = entry.Value.ModifiedSolution;
        var after = await fixture.GetAnalyzerDiagnosticsAsync(project.Name, candidate);
        AssertAnalyzerOccurrences(after, [residual.FilePath!]);
        Assert.AreEqual(before.Single(row => row.FilePath == residual.FilePath).Location, after.Single().Location);
    }

    [TestMethod]
    public async Task CandidateCollection_RetainsOriginalAnalyzerAfterCandidateRemovesReference()
    {
        using var fixture = new Fixture(AnalyzerFixture.Partial);
        var target = fixture.FirstDocument;
        var project = target.Project;
        var residual = project.Documents.Last();
        var original = fixture.Solution;
        var context = new FixAllDiagnosticCollectionContext("fixture", original, SentinelDiagnosticId,
            FixAllScope.Project, target, project, []);
        var candidate = (await RemoveFirstOccurrenceAsync(original, project, CancellationToken.None))
            .RemoveAnalyzerReference(project.Id, project.AnalyzerReferences.Single());

        Assert.HasCount(0, candidate.GetProject(project.Id)!.AnalyzerReferences);
        var result = await new FixAllDiagnosticCollector(fixture.Cache).CollectCandidateAsync(
            context, candidate, CancellationToken.None);
        Assert.IsNotNull(result);
        var remaining = result.Single();
        Assert.AreEqual(residual.Id, remaining.Key.Id);
        var diagnostic = remaining.Value.Single();
        Assert.AreEqual(SentinelDiagnosticId, diagnostic.Id);
        Assert.AreEqual(new LinePosition(0, 27), diagnostic.Location.GetLineSpan().StartLinePosition);
    }

    [TestMethod]
    [DataRow("additional-add")]
    [DataRow("additional-change")]
    [DataRow("additional-remove")]
    [DataRow("config-add")]
    [DataRow("config-change")]
    [DataRow("config-remove")]
    [DataRow("project-reference-add")]
    [DataRow("project-reference-remove")]
    [DataRow("solution-reference-add")]
    [DataRow("solution-reference-remove")]
    [DataRow("new-project-additional")]
    public async Task AnalyzerFixAll_RefusesSourceEditWithUnrepresentedAnalyzerInputChange(string mutation)
    {
        using var fixture = new Fixture(AnalyzerFixture.PartialWithAnalyzerInputs);
        var original = fixture.Solution;
        var target = fixture.FirstDocument;
        var project = target.Project;
        var residual = project.Documents.Last();
        AssertAnalyzerOccurrences(await fixture.GetAnalyzerDiagnosticsAsync(project.Name),
            [target.FilePath!, residual.FilePath!]);
        var preview = await fixture.CreateService(new UnusedVariableProvider("key", behavior: "partial",
                diagnosticId: SentinelDiagnosticId, analyzerInputMutation: mutation))
            .PreviewFixAllAsync("fixture", SentinelDiagnosticId, "project", null, project.Name, CancellationToken.None);

        Assert.IsTrue(string.IsNullOrEmpty(preview.PreviewToken),
            $"Mutation {mutation} reported {preview.FixedCount} fixed and {preview.Changes.Count} displayed changes.");
        Assert.AreEqual(0, preview.FixedCount);
        Assert.HasCount(0, preview.Changes);
        Assert.AreEqual("The provider changed analyzer references, additional files, or analyzer configuration. "
            + "No verified FixAll preview is available; use code_fix_preview on individual occurrences.", preview.GuidanceMessage);
        Assert.AreSame(original, fixture.Solution);
    }

    private static void AssertAnalyzerOccurrences(IReadOnlyList<DiagnosticDto> rows, string[] paths)
    {
        CollectionAssert.AreEquivalent(paths, rows.Select(row => row.FilePath).ToArray());
        Assert.IsTrue(rows.All(row => row.Id == SentinelDiagnosticId && row.Location is { StartLine: 1, StartColumn: 28 }));
    }

    [TestMethod]
    [DataRow(FixAllScope.Document, 2)]
    [DataRow(FixAllScope.Project, 5)]
    [DataRow(FixAllScope.Solution, 7)]
    public async Task CandidateCollection_UsesOriginalProjectIdsAndCountsAddedScopedDocuments(FixAllScope scope, int expectedCount)
    {
        using var fixture = new Fixture();
        var collector = new FixAllDiagnosticCollector(fixture.Cache);
        var target = fixture.FirstDocument;
        var context = new FixAllDiagnosticCollectionContext("fixture", fixture.Solution, "CS0168",
            scope, target, target.Project, []);
        var addedProject = ProjectId.CreateNewId();
        var ignoredDocument = DocumentId.CreateNewId(addedProject);
        var addedDocument = DocumentId.CreateNewId(target.Project.Id);
        var candidate = fixture.Solution
            .AddProject(addedProject, "Added", "Added", LanguageNames.CSharp)
            .WithProjectCompilationOptions(addedProject, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary))
            .AddMetadataReference(addedProject, MetadataReference.CreateFromFile(typeof(object).Assembly.Location))
            .AddDocument(ignoredDocument, "Ignored.cs", SourceText.From("class Ignored { void M() { int extra; } }"))
            .AddDocument(addedDocument, "Added.cs", SourceText.From("class Added { void M() { int extra; } }"));
        var result = await collector.CollectCandidateAsync(context, candidate, CancellationToken.None);
        Assert.IsNotNull(result);
        Assert.AreEqual(expectedCount, result.Values.Sum(items => items.Length));
        var expectedDocuments = scope switch
        {
            FixAllScope.Document => new[] { target.Id },
            FixAllScope.Project => target.Project.DocumentIds.Append(addedDocument).ToArray(),
            _ => fixture.Solution.Projects.SelectMany(project => project.DocumentIds).Append(addedDocument).ToArray(),
        };
        CollectionAssert.AreEquivalent(expectedDocuments, result.Keys.Select(document => document.Id).ToArray());
        Assert.IsTrue(result.Keys.All(document => ReferenceEquals(candidate, document.Project.Solution)));
    }

    [TestMethod]
    public async Task CandidateCollection_HonorsCancellation()
    {
        using var fixture = new Fixture();
        var collector = new FixAllDiagnosticCollector(fixture.Cache);
        var context = new FixAllDiagnosticCollectionContext("fixture", fixture.Solution,
            "CS0168", FixAllScope.Solution, fixture.FirstDocument, fixture.FirstDocument.Project, []);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() =>
            collector.CollectCandidateAsync(context, fixture.Solution, cancellation.Token));
    }

    private static async Task<int> CountAsync(Solution solution)
    {
        var count = 0;
        foreach (var project in solution.Projects)
        {
            var compilation = await project.GetCompilationAsync();
            Assert.IsNotNull(compilation);
            count += compilation.GetDiagnostics().Count(d => d.Id == "CS0168");
        }
        return count;
    }


    private const string SentinelDiagnosticId = DiagnosticQueryServiceRegressionTests.FixAllDiagnosticId;

    private enum AnalyzerFixture { None, MultipleReferences, AdditionalFile, Partial, PartialWithAnalyzerInputs }

    private sealed class Fixture : IDisposable
    {
        public AdhocWorkspace Workspace { get; } = new(MefHostServices.Create(
            MefHostServices.DefaultAssemblies.Add(typeof(DiagnosticQueryServiceRegressionTests.NoCompilationLanguageService).Assembly)));
        public Solution Solution => Workspace.CurrentSolution;
        public PreviewStore Store { get; } = new();
        public CompilationCache Cache { get; }
        public Document FirstDocument => Solution.Projects.First().Documents.First();
        private readonly FailClosedWorkspaceManagerStub _manager;

        public Fixture(AnalyzerFixture analyzerFixture = AnalyzerFixture.None)
        {
            var solution = Workspace.CurrentSolution;
            for (var projectIndex = 0; projectIndex < (analyzerFixture == AnalyzerFixture.MultipleReferences ? 3 : 2); projectIndex++)
            {
                var projectId = ProjectId.CreateNewId();
                solution = solution.AddProject(projectId, $"P{projectIndex}", $"P{projectIndex}", LanguageNames.CSharp)
                    .WithProjectCompilationOptions(projectId, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary))
                    .AddMetadataReference(projectId, MetadataReference.CreateFromFile(typeof(object).Assembly.Location));
                var documentCount = projectIndex == 0 ? 2 : 1;
                for (var index = 0; index < documentCount; index++)
                {
                    var name = $"D{projectIndex}{index}";
                    var includeSentinel = analyzerFixture != AnalyzerFixture.MultipleReferences || index == 0;
                    var declarations = analyzerFixture == AnalyzerFixture.None ? "int first; int other;"
                        : includeSentinel ? "int first;" : "";
                    solution = solution.AddDocument(DocumentId.CreateNewId(projectId), name + ".cs",
                        SourceText.From($"class {name} {{ void M() {{ {declarations} }} }}"),
                        filePath: Path.Combine(Path.GetTempPath(), "FixAllFixture", name + ".cs"));
                }
                var hasAnalyzer = analyzerFixture == AnalyzerFixture.MultipleReferences ? projectIndex < 2
                    : analyzerFixture != AnalyzerFixture.None && projectIndex == 0;
                if (hasAnalyzer)
                {
                    solution = solution.AddAnalyzerReference(projectId,
                        new DiagnosticQueryServiceRegressionTests.InMemoryAnalyzerReference(
                            new DiagnosticQueryServiceRegressionTests.FixAllSentinelAnalyzer(
                                analyzerFixture is AnalyzerFixture.AdditionalFile or AnalyzerFixture.PartialWithAnalyzerInputs,
                                variableName: "first")));
                }
                if (analyzerFixture == AnalyzerFixture.AdditionalFile && projectIndex == 0)
                {
                    solution = solution.AddAdditionalDocument(DocumentId.CreateNewId(projectId), "enabled.txt",
                        SourceText.From("D00.cs"), filePath: Path.Combine(Path.GetTempPath(), "FixAllFixture", "enabled.txt"));
                }
                if (analyzerFixture == AnalyzerFixture.PartialWithAnalyzerInputs && projectIndex == 0)
                {
                    var directory = Path.Combine(Path.GetTempPath(), "FixAllFixture");
                    solution = solution
                        .AddAdditionalDocument(DocumentId.CreateNewId(projectId), "first.txt",
                            SourceText.From("D00.cs"), filePath: Path.Combine(directory, "first.txt"))
                        .AddAdditionalDocument(DocumentId.CreateNewId(projectId), "residual.txt",
                            SourceText.From("D01.cs"), filePath: Path.Combine(directory, "residual.txt"))
                        .AddAnalyzerConfigDocument(DocumentId.CreateNewId(projectId), ".editorconfig",
                            SourceText.From("root = true"), filePath: Path.Combine(directory, ".editorconfig"))
                        .AddAnalyzerReference(new DiagnosticQueryServiceRegressionTests.InMemoryAnalyzerReference(
                            new DiagnosticQueryServiceRegressionTests.FixAllSentinelAnalyzer(requiresAdditionalFile: true, variableName: "unusedSentinel")));
                }
            }
            Assert.IsTrue(Workspace.TryApplyChanges(solution));
            _manager = new FailClosedWorkspaceManagerStub
            {
                GetCurrentSolutionHandler = _ => Solution,
                GetCurrentVersionHandler = _ => 1,
            };
            Cache = new CompilationCache(_manager);
        }

        public FixAllService CreateService(CodeFixProvider provider) => new(
            _manager, Store, Cache, null!, NullLogger<FixAllService>.Instance, [provider]);

        public async Task<IReadOnlyList<DiagnosticDto>> GetAnalyzerDiagnosticsAsync(
            string? projectName, Solution? candidate = null)
        {
            var snapshot = candidate ?? Solution;
            var manager = new FailClosedWorkspaceManagerStub
            {
                GetCurrentSolutionHandler = _ => snapshot,
                GetCurrentVersionHandler = _ => 1,
                ContainsWorkspaceHandler = _ => true,
                GetStatusAsyncHandler = _ => new("fixture", null, 1, "fixture:1", DateTimeOffset.UtcNow,
                    snapshot.ProjectIds.Count, snapshot.Projects.Sum(project => project.DocumentIds.Count), [],
                    IsLoaded: true, IsStale: false, WorkspaceDiagnostics: [], StaleReason: null,
                    RestoreRequired: false, BuildRequired: false),
            };
            using var cache = new CompilationCache(manager);
            var diagnostics = await new DiagnosticQueryService(manager, cache).GetDiagnosticsAsync("fixture",
                new DiagnosticQueryFilters(projectName, null, null, SentinelDiagnosticId), CancellationToken.None);
            return diagnostics.AnalyzerDiagnostics;
        }

        public void Dispose()
        {
            Cache.Dispose();
            Workspace.Dispose();
        }
    }

    private sealed class UnusedVariableProvider(string? key, bool mixedKeys = false, string behavior = "fix",
        string diagnosticId = "CS0168", string? analyzerInputMutation = null) : CodeFixProvider
    {
        public override ImmutableArray<string> FixableDiagnosticIds => [diagnosticId];
        public override FixAllProvider GetFixAllProvider() => behavior is "partial"
            ? new PartialFixAllProvider(analyzerInputMutation) : behavior is "no-reduction" or "zero-reduction" or "unchanged" or "missing-project" or "missing-document" or "missing-other-document" or "missing-other-project"
            ? new IneffectiveFixAllProvider(behavior) : WellKnownFixAllProviders.BatchFixer;

        public override async Task RegisterCodeFixesAsync(CodeFixContext context)
        {
            if (behavior == "none") return;
            var root = await context.Document.GetSyntaxRootAsync(context.CancellationToken);
            Assert.IsNotNull(root);
            var variable = root.FindNode(context.Span).FirstAncestorOrSelf<VariableDeclaratorSyntax>();
            Assert.IsNotNull(variable);
            var selectedKey = mixedKeys && variable.Identifier.ValueText == "other" ? "other-key" : key;
            context.RegisterCodeFix(CodeAction.Create("Remove unused variable", _ =>
                Task.FromResult(behavior == "noop" ? context.Document
                    : context.Document.WithSyntaxRoot(root.RemoveNode(variable.Parent!.Parent!, SyntaxRemoveOptions.KeepNoTrivia)!)),
                selectedKey), context.Diagnostics);
        }
    }

    private static async Task<Solution> RemoveFirstOccurrenceAsync(
        Solution solution, Project project, CancellationToken cancellationToken)
    {
        var document = project.Documents.First();
        var text = await document.GetTextAsync(cancellationToken);
        return solution.WithDocumentText(document.Id,
            SourceText.From(text.ToString().Replace("int first;", "", StringComparison.Ordinal)));
    }

    private sealed class PartialFixAllProvider(string? mutation) : FixAllProvider
    {
        public override Task<CodeAction?> GetFixAsync(FixAllContext context)
        {
            CodeAction action = CodeAction.Create("Fix one occurrence", async ct =>
            {
                var project = context.Project;
                var candidate = await RemoveFirstOccurrenceAsync(context.Solution, project, ct);
                if (mutation is null)
                    return candidate;

                var directory = Path.GetDirectoryName(project.Documents.First().FilePath)!;
                var residualInput = project.AdditionalDocuments.Single(document => document.Name == "residual.txt").Id;
                var config = project.AnalyzerConfigDocuments.Single().Id;
                var analyzer = new DiagnosticQueryServiceRegressionTests.InMemoryAnalyzerReference(
                    new DiagnosticQueryServiceRegressionTests.FixAllSentinelAnalyzer(requiresAdditionalFile: true, variableName: "first"));
                var addedProjectId = ProjectId.CreateNewId();
                return mutation switch
                {
                    "additional-add" => candidate.AddAdditionalDocument(DocumentId.CreateNewId(project.Id), "extra.txt",
                        SourceText.From("unmatched"), filePath: Path.Combine(directory, "extra.txt")),
                    "additional-change" => candidate.WithAdditionalDocumentText(residualInput, SourceText.From("unmatched")),
                    "additional-remove" => candidate.RemoveAdditionalDocument(residualInput),
                    "config-add" => candidate.AddAnalyzerConfigDocument(DocumentId.CreateNewId(project.Id), "extra.globalconfig",
                        SourceText.From($"is_global = true\ndotnet_diagnostic.{SentinelDiagnosticId}.severity = none"),
                        filePath: Path.Combine(directory, "extra.globalconfig")),
                    "config-change" => candidate.WithAnalyzerConfigDocumentText(config,
                        SourceText.From($"root = true\n[*.cs]\ndotnet_diagnostic.{SentinelDiagnosticId}.severity = none")),
                    "config-remove" => candidate.RemoveAnalyzerConfigDocument(config),
                    "project-reference-add" => candidate.AddAnalyzerReference(project.Id, analyzer),
                    "project-reference-remove" => candidate.RemoveAnalyzerReference(project.Id, project.AnalyzerReferences.Single()),
                    "solution-reference-add" => candidate.AddAnalyzerReference(analyzer),
                    "solution-reference-remove" => candidate.RemoveAnalyzerReference(candidate.AnalyzerReferences.Single()),
                    "new-project-additional" => candidate.AddProject(addedProjectId, "Extra", "Extra", LanguageNames.CSharp)
                        .AddAdditionalDocument(DocumentId.CreateNewId(addedProjectId), "extra.txt", SourceText.From("unmatched")),
                    _ => throw new ArgumentException("Unexpected fixture mutation."),
                };
            }, context.CodeActionEquivalenceKey);
            return Task.FromResult<CodeAction?>(action);
        }
    }

    private sealed class IneffectiveFixAllProvider(string behavior) : FixAllProvider
    {
        public override Task<CodeAction?> GetFixAsync(FixAllContext context)
        {
            CodeAction action = CodeAction.Create("Ineffective", _ =>
            {
                var candidate = behavior switch
                {
                    "missing-project" => context.Solution.RemoveProject(context.Project.Id),
                    "missing-document" => context.Solution.RemoveDocument(context.Document!.Id),
                    "missing-other-document" => context.Solution.RemoveDocument(context.Project.Documents.Last().Id),
                    "missing-other-project" => context.Solution.RemoveProject(context.Solution.ProjectIds.Last()),
                    "unchanged" => context.Solution,
                    _ => context.Solution.WithDocumentText(context.Document!.Id,
                        SourceText.From(behavior == "zero-reduction"
                            ? "class Changed { void M() { int first; int other; } }"
                            : "class Changed { void M() { int first; int other; int extra; } }")),
                };
                return Task.FromResult(candidate);
            }, context.CodeActionEquivalenceKey);
            return Task.FromResult<CodeAction?>(action);
        }
    }
}
