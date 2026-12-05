using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.Diagnostics;
using RoslynMcp.Core.Services;

namespace RoslynMcp.Roslyn.Services;

internal sealed record FixAllDiagnosticCollectionContext(
    string WorkspaceId,
    Solution Solution,
    string DiagnosticId,
    FixAllScope Scope,
    Document TargetDocument,
    Project TargetProject,
    ImmutableArray<DiagnosticAnalyzer> IdeFeaturesAnalyzers);

internal sealed class FixAllDiagnosticCollectionUnavailableException : InvalidOperationException;

internal sealed class FixAllDiagnosticCollector(ICompilationCache compilationCache)
{
    internal async Task<ImmutableDictionary<Document, ImmutableArray<Diagnostic>>> CollectAsync(
        FixAllDiagnosticCollectionContext context,
        CancellationToken cancellationToken) =>
        await CollectCoreAsync(context, context.Solution, useCache: true, cancellationToken).ConfigureAwait(false)
        ?? throw new FixAllDiagnosticCollectionUnavailableException();

    /// <summary>
    /// Re-diagnoses the candidate snapshot without reading or modifying the live compilation cache.
    /// A missing required scope target or compilation makes verification unavailable, never empty.
    /// </summary>
    internal Task<ImmutableDictionary<Document, ImmutableArray<Diagnostic>>?> CollectCandidateAsync(
        FixAllDiagnosticCollectionContext context,
        Solution candidate,
        CancellationToken cancellationToken) =>
        CollectCoreAsync(context, candidate, useCache: false, cancellationToken);

    private async Task<ImmutableDictionary<Document, ImmutableArray<Diagnostic>>?> CollectCoreAsync(
        FixAllDiagnosticCollectionContext context,
        Solution solution,
        bool useCache,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var originalProjects = context.Scope == FixAllScope.Solution
            ? context.Solution.Projects.ToArray()
            : [context.TargetProject];
        var originalDocumentIds = context.Scope == FixAllScope.Document
            ? [context.TargetDocument.Id]
            : originalProjects.SelectMany(project => project.DocumentIds).ToArray();
        if (originalDocumentIds.Any(id => solution.GetDocument(id) is null))
        {
            return null;
        }

        var builder = ImmutableDictionary.CreateBuilder<Document, ImmutableArray<Diagnostic>>();
        foreach (var originalProject in originalProjects)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var project = solution.GetProject(originalProject.Id);
            if (project is null)
            {
                return null;
            }
            var compilation = useCache
                ? await compilationCache.GetCompilationAsync(context.WorkspaceId, project, cancellationToken).ConfigureAwait(false)
                : await project.GetCompilationAsync(cancellationToken).ConfigureAwait(false);
            if (compilation is null)
            {
                return null;
            }

            // Select from the original project in both passes, so a provider cannot make
            // residual diagnostics disappear by removing an analyzer reference from the candidate.
            var projectAnalyzers = GetProjectAnalyzers(originalProject, context.DiagnosticId, cancellationToken);
            var analyzers = FixAllService.SelectAnalyzersForFixAllCollection(
                context.DiagnosticId, context.IdeFeaturesAnalyzers, projectAnalyzers);

            var diagnostics = analyzers.IsEmpty
                ? compilation.GetDiagnostics(cancellationToken)
                : await compilation.WithAnalyzers(analyzers, project.AnalyzerOptions)
                    .GetAnalyzerDiagnosticsAsync(cancellationToken).ConfigureAwait(false);

            foreach (var group in diagnostics.Where(IsRequestedSourceDiagnostic)
                         .GroupBy(diagnostic => diagnostic.Location.SourceTree))
            {
                if (group.Key is null)
                {
                    continue;
                }

                var document = project.GetDocument(group.Key);
                if (document is null ||
                    (context.Scope == FixAllScope.Document && document.Id != context.TargetDocument.Id))
                {
                    continue;
                }

                builder[document] = group.ToImmutableArray();
            }
        }

        return builder.ToImmutable();

        bool IsRequestedSourceDiagnostic(Diagnostic diagnostic) =>
            diagnostic.Id == context.DiagnosticId && diagnostic.Location.IsInSource;
    }

    private static ImmutableArray<DiagnosticAnalyzer> GetProjectAnalyzers(
        Project project,
        string diagnosticId,
        CancellationToken cancellationToken)
    {
        var analyzers = new HashSet<DiagnosticAnalyzer>(ReferenceEqualityComparer.Instance);
        foreach (var reference in project.AnalyzerReferences)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var analyzer in reference.GetAnalyzers(project.Language))
            {
                if (analyzer.SupportedDiagnostics.Any(descriptor => descriptor.Id == diagnosticId))
                {
                    analyzers.Add(analyzer);
                }
            }
        }

        return [.. analyzers];
    }
}
