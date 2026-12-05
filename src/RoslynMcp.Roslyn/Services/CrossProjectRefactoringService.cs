using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.Text;
using RoslynMcp.Core.Models;
using RoslynMcp.Core.Services;
using RoslynMcp.Roslyn.Contracts;
using RoslynMcp.Roslyn.Helpers;

namespace RoslynMcp.Roslyn.Services;

public sealed class CrossProjectRefactoringService : ICrossProjectRefactoringService
{
    private const string TypeResolutionCorrection =
        "The selected type could not be resolved. Select a declaration from the loaded source document and retry.";

    private const string InterfaceFileCollisionCorrection =
        "Target interface file already exists. Choose a different interface name or resolve the destination collision before previewing again.";

    private readonly IWorkspaceManager _workspace;
    private readonly IPreviewStore _previewStore;
    private readonly ICompilationCache _compilationCache;

    public CrossProjectRefactoringService(
        IWorkspaceManager workspace,
        IPreviewStore previewStore,
        ICompilationCache compilationCache)
    {
        _workspace = workspace;
        _previewStore = previewStore;
        _compilationCache = compilationCache;
    }

    public async Task<RefactoringPreviewDto> PreviewMoveTypeToProjectAsync(
        string workspaceId,
        string sourceFilePath,
        string typeName,
        string targetProjectName,
        string? targetNamespace,
        CancellationToken ct,
        bool preserveNamespace = false)
    {
        var solution = _workspace.GetCurrentSolution(workspaceId);
        var sourceDocument = SymbolResolver.FindDocument(solution, sourceFilePath)
            ?? throw new InvalidOperationException($"Document not found: {sourceFilePath}");
        var targetProject = ResolveProject(solution, targetProjectName);

        if (sourceDocument.Project.Id == targetProject.Id)
        {
            throw new PublicInvalidOperationException("Source and target projects must be different for move-type-to-project.");
        }

        var sourceRoot = await sourceDocument.GetSyntaxRootAsync(ct).ConfigureAwait(false) as CompilationUnitSyntax
            ?? throw new InvalidOperationException("Source document must be a C# compilation unit.");
        var typeDeclaration = FindMovableTypeDeclaration(sourceRoot, typeName);
        MovedDeclarationFileWriter.EnsureTopLevelDeclaration(typeDeclaration);
        var semanticModel = await sourceDocument.GetSemanticModelAsync(ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Semantic model could not be created for the source document.");
        var typeSymbol = semanticModel.GetDeclaredSymbol(typeDeclaration, ct) as INamedTypeSymbol
            ?? throw new PublicInvalidOperationException(TypeResolutionCorrection);

        if (typeSymbol.DeclaringSyntaxReferences.Length > 1)
        {
            throw new PublicInvalidOperationException(
                "Moving a type with multiple declarations is unsupported. Select a type with a single declaration.");
        }

        var sourceDocumentFilePath = sourceDocument.FilePath
            ?? throw new InvalidOperationException("Source document must have a file path on disk.");
        var targetProjectDirectory = Path.GetDirectoryName(targetProject.FilePath)
            ?? throw new InvalidOperationException("Target project must have a file path on disk.");

        var currentNamespace = GetContainingNamespace(typeSymbol);
        string resolvedTargetNamespace;
        if (!string.IsNullOrWhiteSpace(targetNamespace))
        {
            resolvedTargetNamespace = targetNamespace.Trim();
        }
        else if (preserveNamespace)
        {
            resolvedTargetNamespace = currentNamespace;
        }
        else
        {
            resolvedTargetNamespace = DeriveTargetNamespace(targetProject);
        }

        var targetFilePath = Path.Combine(targetProjectDirectory, Path.GetFileName(sourceDocumentFilePath));
        if (File.Exists(targetFilePath))
        {
            throw new PublicInvalidOperationException(
                "Target file already exists. Resolve the destination collision or choose a different destination project before previewing again.");
        }

        var destinationNamespace = ReceivingNamespaceFactory.Create(resolvedTargetNamespace,
            ReceivingNamespaceFactory.RequireCSharpOptions(targetProject.ParseOptions));
        destinationNamespace = MovedDeclarationFileWriter.FrameNamespace(destinationNamespace,
            SyntaxFactory.TriviaList(SyntaxFactory.CarriageReturnLineFeed));
        var (movedRoot, movedTypeIdentifier) = MovedDeclarationFileWriter.CreateCompilationUnit(
            sourceRoot, typeDeclaration, sourceRoot.Usings, destinationNamespace, semanticModel, ct);
        // Item #1 — pass folders so MSBuildWorkspace.TryApplyChanges resolves the disk path
        // consistently with our explicit write. Without folders, Roslyn resolves cross-project
        // adds to {targetProjectDir}/{fileName} and produces a rogue project-root copy.
        var movedDocFolders = ProjectMetadataParser.ComputeDocumentFolders(targetProject.FilePath, targetFilePath);
        var movedDocument = targetProject.AddDocument(
            Path.GetFileName(targetFilePath),
            SourceText.From(movedRoot.ToFullString()),
            folders: movedDocFolders,
            filePath: targetFilePath);

        var updatedSolution = EnsureProjectReference(movedDocument.Project.Solution, sourceDocument.Project.Id, targetProject.Id);

        var updatedSourceRoot = MovedDeclarationFileWriter.RemoveDeclaration(sourceRoot, typeDeclaration);
        updatedSolution = NamespaceMemberClassifier.HasRemainingContent(updatedSourceRoot)
            ? updatedSolution.WithDocumentSyntaxRoot(sourceDocument.Id, updatedSourceRoot)
            : updatedSolution.RemoveDocument(sourceDocument.Id);

        await MovedTypeDestinationIdentity.EnsureAvailableAsync(targetProject, movedDocument, movedTypeIdentifier,
            updatedSolution, originalDeclarationInTargetProject: null, ct).ConfigureAwait(false);
        var changes = await SolutionDiffHelper.ComputeChangesAsync(solution, updatedSolution, ct).ConfigureAwait(false);
        var description = $"Move type '{typeName}' to project '{targetProject.Name}'";
        var token = _previewStore.Store(workspaceId, updatedSolution, _workspace.GetCurrentVersion(workspaceId), description, changes);
        return new RefactoringPreviewDto(token, description, changes, null);
    }

    public async Task<RefactoringPreviewDto> PreviewExtractInterfaceAsync(
        string workspaceId,
        string filePath,
        string typeName,
        string? interfaceName,
        string? targetProjectName,
        CancellationToken ct)
    {
        var solution = _workspace.GetCurrentSolution(workspaceId);
        var (updatedSolution, afterRepin) = await BuildExtractInterfaceSolutionAsync(workspaceId, solution, filePath, typeName,
            interfaceName, targetProjectName, "extract_interface_cross_project_preview", ct).ConfigureAwait(false);
        var resolvedInterfaceName = string.IsNullOrWhiteSpace(interfaceName) ? $"I{typeName}" : interfaceName;
        updatedSolution = await InterfaceLinkedDocumentReconciler.ReconcileLinkedCopiesAsync(solution, updatedSolution,
            InterfaceLinkedDocumentReconciler.DocumentsChangedSince(afterRepin, updatedSolution),
            InterfaceLinkedDocumentReconciler.ResolveGeneratedInterfaceProjectId(solution, updatedSolution, resolvedInterfaceName),
            InterfaceLinkedDocumentReconciler.CrossProjectRemedy, ct).ConfigureAwait(false);
        await InterfacePreviewCompilationGate.ValidateAsync(solution, updatedSolution, InterfacePreviewCompilationGate.ReceivingProjectRemedy, ct).ConfigureAwait(false);
        var changes = await SolutionDiffHelper.ComputeChangesAsync(solution, updatedSolution, ct).ConfigureAwait(false);
        var description = $"Extract interface '{resolvedInterfaceName}' from '{typeName}'";
        var token = _previewStore.Store(workspaceId, updatedSolution, _workspace.GetCurrentVersion(workspaceId), description, changes);
        return new RefactoringPreviewDto(token, description, changes, null);
    }

    /// <returns>
    /// The solution, and the same solution just after the re-pin (before the base list): documents that differ between the two
    /// are the ones this route edited in one copy only, the ones a linked-copy reconciliation has to propagate.
    /// </returns>
    internal async Task<(Solution Solution, Solution AfterRepin)> BuildExtractInterfaceSolutionAsync(
        string workspaceId, Solution solution, string filePath, string typeName,
        string? interfaceName, string? targetProjectName, string toolName, CancellationToken ct)
    {
        var sourceDocument = SymbolResolver.FindDocument(solution, filePath)
            ?? throw new PublicInvalidOperationException(
                "Document not found in the workspace. Select a C# document from the loaded workspace and retry.");
        var sourceRoot = await sourceDocument.GetSyntaxRootAsync(ct).ConfigureAwait(false) as CompilationUnitSyntax
            ?? throw new PublicInvalidOperationException("Source document must be a C# compilation unit.");
        var typeDeclaration = FindTypeDeclaration(sourceRoot, typeName, toolName, UnsupportedTypeKindRefusal.ClassAndStruct);
        var semanticModel = await sourceDocument.GetSemanticModelAsync(ct).ConfigureAwait(false)
            ?? throw InvalidOperationErrors.Internal("Semantic model could not be created for the source document.");
        var typeSymbol = semanticModel.GetDeclaredSymbol(typeDeclaration, ct) as INamedTypeSymbol
            ?? throw new PublicInvalidOperationException(TypeResolutionCorrection);

        if (typeSymbol.TypeKind is not TypeKind.Class and not TypeKind.Struct)
        {
            throw new PublicInvalidOperationException("Extract interface currently supports classes and structs only.");
        }

        var resolvedInterfaceName = string.IsNullOrWhiteSpace(interfaceName) ? $"I{typeName}" : interfaceName;
        var targetProject = string.IsNullOrWhiteSpace(targetProjectName)
            ? sourceDocument.Project
            : ResolveProject(solution, targetProjectName);
        var targetProjectDirectory = Path.GetDirectoryName(targetProject.FilePath)
            ?? throw new PublicInvalidOperationException("Target project must have a file path on disk.");

        var isCrossProject = targetProject.Id != sourceDocument.Project.Id;

        var (interfaceDirectory, namespaceName) = ResolveInterfaceDestination(
            sourceDocument.Project, targetProject, targetProjectDirectory, typeSymbol);

        await DetectExistingTypeConflictAsync(
            workspaceId, _compilationCache, solution, namespaceName, resolvedInterfaceName, ct).ConfigureAwait(false);

        // gh #765 — the projector records every type the projected members refer to; the generated
        // interface file's using block is built from those symbols (plus applicable source
        // aliases/static/globals) instead of a text-grep that dropped source-project usings.
        var nullableProjection = new InterfaceNullableProjection();
        var projector = await InterfaceMemberProjector.CreateAsync(sourceDocument, nullableProjection, targetProject, ct).ConfigureAwait(false);
        var destinationGlobalPlainNamespaces = await UsingDirectiveSynthesizer
            .GetProjectGlobalPlainNamespacesAsync(targetProject, ct).ConfigureAwait(false);
        var interfaceRoot = CreateInterfaceCompilationUnit(sourceRoot, typeDeclaration, typeSymbol, resolvedInterfaceName, namespaceName, isCrossProject,
            ReceivingNamespaceFactory.RequireCSharpOptions(targetProject.ParseOptions), projector,
            destinationGlobalPlainNamespaces, semanticModel, ct);
        var interfaceFilePath = Path.Combine(interfaceDirectory, resolvedInterfaceName + ".cs");
        if (File.Exists(interfaceFilePath))
        {
            throw new PublicInvalidOperationException(InterfaceFileCollisionCorrection);
        }

        // BUG-004: Do not normalize whitespace on the entire compilation unit — that re-flows
        // unrelated code (collapses multi-line bodies, reshuffles format specifiers). The base list
        // is added by a targeted node replacement. The interface document and project reference are
        // added first so the base-list spelling is bound against the generated symbol, not guessed
        // from its name.

        // Item #1 — pass folders so MSBuildWorkspace resolves the disk path consistently.
        var interfaceFolders = ProjectMetadataParser.ComputeDocumentFolders(targetProject.FilePath, interfaceFilePath);
        var interfaceDocumentId = DocumentId.CreateNewId(targetProject.Id);
        var updatedSolution = solution.AddDocument(
            interfaceDocumentId,
            resolvedInterfaceName + ".cs",
            SourceText.From(interfaceRoot.ToFullString()),
            folders: interfaceFolders,
            filePath: interfaceFilePath);

        if (isCrossProject)
        {
            updatedSolution = EnsureProjectReference(updatedSolution, sourceDocument.Project.Id, targetProject.Id);
            updatedSolution = await EnsureSignatureReferencesAsync(
                updatedSolution, sourceDocument.Project.Id, targetProject.Id, projector.ReferencedTypes, ct).ConfigureAwait(false);
        }

        return await ApplyGeneratedInterfaceAsync(
            updatedSolution, nullableProjection, interfaceDocumentId, interfaceRoot, sourceDocument, typeDeclaration, ct).ConfigureAwait(false);
    }

    public async Task<RefactoringPreviewDto> PreviewDependencyInversionAsync(
        string workspaceId,
        string filePath,
        string typeName,
        string? interfaceName,
        string interfaceProjectName,
        CancellationToken ct)
    {
        var solution = _workspace.GetCurrentSolution(workspaceId);
        var sourceDocument = SymbolResolver.FindDocument(solution, filePath)
            ?? throw new InvalidOperationException($"Document not found: {filePath}");
        var sourceRoot = await sourceDocument.GetSyntaxRootAsync(ct).ConfigureAwait(false) as CompilationUnitSyntax
            ?? throw new InvalidOperationException("Source document must be a C# compilation unit.");
        var typeDeclaration = FindTypeDeclaration(sourceRoot, typeName,
            "dependency_inversion_preview", UnsupportedTypeKindRefusal.ClassAndStruct);
        var semanticModel = await sourceDocument.GetSemanticModelAsync(ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Semantic model could not be created for the source document.");
        var typeSymbol = semanticModel.GetDeclaredSymbol(typeDeclaration, ct) as INamedTypeSymbol
            ?? throw new PublicInvalidOperationException(TypeResolutionCorrection);

        var resolvedInterfaceName = string.IsNullOrWhiteSpace(interfaceName) ? $"I{typeName}" : interfaceName;
        var (updatedSolution, interfaceDocumentId, afterRepin) = await CreateInterfaceExtractionSolutionAsync(
            workspaceId,
            _compilationCache,
            solution,
            sourceDocument,
            sourceRoot,
            typeDeclaration,
            typeSymbol,
            resolvedInterfaceName,
            interfaceProjectName,
            ct).ConfigureAwait(false);

        // A symbol-identity lookup, not a display-string metadata name: the display string escapes keyword namespace
        // segments (`@namespace.Type`), which no metadata lookup finds.
        var updatedSourceCompilation = await updatedSolution.GetProject(sourceDocument.Project.Id)!
            .GetCompilationAsync(ct).ConfigureAwait(false);
        var updatedConcreteType = (updatedSourceCompilation is null ? null : SymbolFinder.FindSimilarSymbols(typeSymbol, updatedSourceCompilation, ct).FirstOrDefault())
            ?? throw new PublicInvalidOperationException(
                "The selected type could not be resolved after interface extraction. Check its declaration and project references before previewing again.");

        // Only documents that actually reference the extracted concrete type can hold a
        // constructor parameter typed at it. Use Roslyn's reference index (which honours the
        // project dependency graph, including transitive project references) to visit just those
        // documents instead of building a semantic model for every document in the solution.
        var references = await SymbolFinder.FindReferencesAsync(updatedConcreteType, updatedSolution, ct).ConfigureAwait(false);
        var referencingDocuments = references
            .SelectMany(reference => reference.Locations)
            .Select(location => location.Document)
            .DistinctBy(located => located.Id);

        var generatedInterface = await GeneratedInterfaceReference.ResolveGeneratedAsync(updatedSolution, interfaceDocumentId, ct).ConfigureAwait(false);
        var interfaceProjectId = interfaceDocumentId.ProjectId;

        foreach (var located in referencingDocuments)
        {
            // A source-generated document is not editable: the generator owns its text, so its constructors stay as emitted.
            var document = ReferenceDocumentResolver.ResolveEditable(updatedSolution, located);
            if (document is null)
            {
                continue;
            }

            var documentId = document.Id;
            var root = await document.GetSyntaxRootAsync(ct).ConfigureAwait(false)
                ?? throw InvalidOperationErrors.Internal($"Syntax for reference document '{document.Name}' is unavailable.");
            var model = await document.GetSemanticModelAsync(ct).ConfigureAwait(false)
                ?? throw InvalidOperationErrors.Internal($"Semantic model for reference document '{document.Name}' is unavailable.");

            var parameterSpans = root.DescendantNodes()
                .OfType<ParameterSyntax>()
                .Where(parameter => parameter.FirstAncestorOrSelf<ConstructorDeclarationSyntax>() is not null && parameter.Type is not null)
                .Where(parameter => GeneratedInterfaceReference.IsSame(model.GetTypeInfo(parameter.Type!, ct).Type, updatedConcreteType))
                .Select(parameter => parameter.Span)
                .ToArray();

            if (parameterSpans.Length == 0)
            {
                continue;
            }

            // Require the exact interface project, not an assembly with the same simple name.
            // EnsureProjectReference preserves an existing edge and makes an alias-only edge
            // globally visible for the generated interface spelling.
            var consumerProject = document.Project;
            var withReference = EnsureProjectReference(updatedSolution, consumerProject.Id, interfaceProjectId);
            if (!ReferenceEquals(withReference, updatedSolution))
            {
                updatedSolution = withReference;
                document = updatedSolution.GetDocument(documentId)!;
                root = await document.GetSyntaxRootAsync(ct).ConfigureAwait(false)
                    ?? throw InvalidOperationErrors.Internal($"Syntax for reference document '{document.Name}' is unavailable.");
                model = await document.GetSemanticModelAsync(ct).ConfigureAwait(false)
                    ?? throw InvalidOperationErrors.Internal($"Semantic model for reference document '{document.Name}' is unavailable.");
            }

            var parameters = root.DescendantNodes().OfType<ParameterSyntax>()
                .Where(parameter => parameterSpans.Contains(parameter.Span))
                .ToArray();
            var updatedRoot = root.ReplaceNodes(
                parameters,
                (original, _) =>
                {
                    // FORMAT-BUG-002: Preserve the original type node's surrounding trivia, or the
                    // trailing space between type and parameter name is lost
                    // (`IAnimalServiceservice` instead of `IAnimalService service`). The spelling is
                    // bound against the generated symbol at this parameter, not guessed from its name.
                    var replacementType = GeneratedInterfaceReference.Create(generatedInterface, model, original.Type!.SpanStart)
                        .WithTriviaFrom(original.Type!);
                    return original.WithType(replacementType);
                });
            updatedSolution = updatedSolution.WithDocumentSyntaxRoot(document.Id, updatedRoot);
        }

        updatedSolution = await InterfaceLinkedDocumentReconciler.ReconcileLinkedCopiesAsync(solution, updatedSolution,
            InterfaceLinkedDocumentReconciler.DocumentsChangedSince(afterRepin, updatedSolution), interfaceProjectId,
            InterfaceLinkedDocumentReconciler.CrossProjectRemedy, ct).ConfigureAwait(false);
        await InterfacePreviewCompilationGate.ValidateAsync(solution, updatedSolution, InterfacePreviewCompilationGate.ReceivingProjectRemedy, ct).ConfigureAwait(false);
        var changes = await SolutionDiffHelper.ComputeChangesAsync(solution, updatedSolution, ct).ConfigureAwait(false);
        var description = $"Extract interface '{resolvedInterfaceName}' from '{typeName}' and update constructor dependencies";
        var token = _previewStore.Store(workspaceId, updatedSolution, _workspace.GetCurrentVersion(workspaceId), description, changes);
        return new RefactoringPreviewDto(token, description, changes, null);
    }

    private static (string Directory, string Namespace) ResolveInterfaceDestination(
        Project sourceProject, Project targetProject, string projectDirectory, INamedTypeSymbol sourceType)
    {
        if (sourceProject.Id == targetProject.Id)
        {
            return (projectDirectory, GetContainingNamespace(sourceType));
        }

        var directory = ResolvePreferredInterfaceSubdirectory(targetProject, projectDirectory);
        return (directory, DeriveTargetNamespaceForPath(targetProject, projectDirectory, directory));
    }

    private static string ResolvePreferredInterfaceSubdirectory(Project targetProject, string projectDirectory)
    {
        var conventional = new[] { "Interfaces", "Abstractions", "Contracts" };
        foreach (var dir in conventional)
        {
            var path = Path.Combine(projectDirectory, dir);
            if (Directory.Exists(path))
                return path;
        }

        foreach (var doc in targetProject.Documents)
        {
            if (doc.FilePath is null || !FileSystemPath.IsStrictDescendant(projectDirectory, doc.FilePath))
                continue;

            var rel = Path.GetRelativePath(projectDirectory, doc.FilePath);
            var firstSegment = rel.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .FirstOrDefault();
            if (firstSegment is not null &&
                conventional.Any(s => string.Equals(s, firstSegment, StringComparison.OrdinalIgnoreCase)))
            {
                return Path.Combine(projectDirectory, firstSegment);
            }
        }

        return projectDirectory;
    }

    private static Project ResolveProject(Solution solution, string targetProjectName)
    {
        return solution.Projects.FirstOrDefault(project =>
                   string.Equals(project.Name, targetProjectName, StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(project.FilePath, targetProjectName, StringComparison.OrdinalIgnoreCase))
               ?? throw WorkspaceProjectResolver.NotFound(solution.Projects.Select(project => project.Name));
    }

    /// <summary>
    /// Finds the class/struct/record/interface declaration named <paramref name="typeName"/>. A same-named
    /// enum or delegate is refused by kind (not reported as missing), and only when no type declaration matched.
    /// </summary>
    private static TypeDeclarationSyntax FindTypeDeclaration(
        CompilationUnitSyntax root, string typeName, string toolName, string supportedKinds)
    {
        SyntaxNode? unsupported = null;
        foreach (var node in FindTypeLikeNodes(root, typeName))
        {
            if (node is TypeDeclarationSyntax declaration) return declaration;
            unsupported ??= node;
        }

        throw unsupported is not null
            ? UnsupportedTypeKindRefusal.Create(unsupported.Kind(), toolName, supportedKinds)
            : TypeNotFound();
    }

    /// <summary>
    /// Finds the first type-like declaration (class, struct, record, interface, enum or delegate) named
    /// <paramref name="typeName"/>: every kind the move route can relocate.
    /// </summary>
    private static MemberDeclarationSyntax FindMovableTypeDeclaration(CompilationUnitSyntax root, string typeName) =>
        FindTypeLikeNodes(root, typeName).OfType<MemberDeclarationSyntax>().FirstOrDefault()
        ?? throw TypeNotFound();

    private static IEnumerable<SyntaxNode> FindTypeLikeNodes(CompilationUnitSyntax root, string typeName) =>
        root.DescendantNodes().Where(node =>
            string.Equals(NamespaceMemberClassifier.GetTypeLikeName(node), typeName, StringComparison.Ordinal));

    private static PublicInvalidOperationException TypeNotFound() =>
        new("Type was not found in the source document. Select a declaration from that document and retry.");

    private static string GetContainingNamespace(INamedTypeSymbol typeSymbol)
    {
        return typeSymbol.ContainingNamespace.IsGlobalNamespace
            ? string.Empty
            : typeSymbol.ContainingNamespace.ToDisplayString();
    }

    private static string DeriveTargetNamespace(Project targetProject)
    {
        // Use the project's default namespace if available, otherwise fall back to the project name
        return targetProject.DefaultNamespace
            ?? targetProject.AssemblyName
            ?? targetProject.Name;
    }

    /// <summary>
    /// FLAG-10C: Derive a namespace that matches the file's on-disk location relative to the
    /// project root. If the interface is being placed in a subdirectory like <c>Interfaces/</c>,
    /// the returned namespace becomes <c>{base}.Interfaces</c> so the new file is consistent with
    /// the conventional sibling files in the same folder.
    /// </summary>
    private static string DeriveTargetNamespaceForPath(Project targetProject, string projectDirectory, string interfaceDirectory)
    {
        var baseNamespace = DeriveTargetNamespace(targetProject);
        if (string.IsNullOrWhiteSpace(projectDirectory) ||
            string.IsNullOrWhiteSpace(interfaceDirectory) ||
            string.Equals(projectDirectory, interfaceDirectory, StringComparison.OrdinalIgnoreCase))
        {
            return baseNamespace;
        }

        var relative = Path.GetRelativePath(projectDirectory, interfaceDirectory);
        if (string.IsNullOrWhiteSpace(relative) || relative == ".")
        {
            return baseNamespace;
        }

        var segments = relative
            .Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(segment => !string.Equals(segment, ".", StringComparison.Ordinal))
            .Select(segment => segment.Replace(' ', '_'))
            .ToArray();

        if (segments.Length == 0)
        {
            return baseNamespace;
        }

        var suffix = string.Join('.', segments);
        return string.IsNullOrWhiteSpace(baseNamespace) ? suffix : $"{baseNamespace}.{suffix}";
    }

    private static async Task DetectExistingTypeConflictAsync(
        string workspaceId, ICompilationCache compilationCache,
        Solution solution, string namespaceName, string typeName, CancellationToken ct)
    {
        var fullyQualifiedName = string.IsNullOrWhiteSpace(namespaceName)
            ? typeName
            : $"{namespaceName}.{typeName}";

        foreach (var project in solution.Projects)
        {
            var compilation = await InterfaceConflictCompilation.RequireAsync(
                workspaceId, compilationCache, project, ct).ConfigureAwait(false);
            if (compilation.GetTypeByMetadataName(fullyQualifiedName) is not null)
            {
                throw new PublicInvalidOperationException(
                    $"The requested interface name already exists in project '{project.Name}' " +
                    $"(namespace '{namespaceName}'). Choose a different interface name to avoid conflicts.");
            }
        }
    }

    private static CompilationUnitSyntax CreateInterfaceCompilationUnit(
        CompilationUnitSyntax sourceRoot,
        TypeDeclarationSyntax typeDeclaration,
        INamedTypeSymbol typeSymbol,
        string interfaceName,
        string namespaceName,
        bool isCrossProject,
        CSharpParseOptions receivingOptions,
        InterfaceMemberProjector projector,
        IReadOnlyCollection<string> destinationGlobalPlainNamespaces,
        SemanticModel sourceSemanticModel,
        CancellationToken ct)
    {
        var interfaceMembers = typeSymbol.GetMembers().Where(InterfaceMemberProjector.IsProjectable).Select(projector.Project).ToList();

        if (interfaceMembers.Count == 0)
        {
            throw new PublicInvalidOperationException($"Type '{typeSymbol.Name}' does not have public instance members that can be extracted.");
        }

        // BUG-003: Match the source type's accessibility. A cross-project extraction MUST stay
        // public because the interface is moved into a different assembly and an internal
        // interface would not be visible to consumers; for in-project extraction we honor
        // internal/private types so we don't accidentally widen visibility.
        var matchSourceAccessibility = !isCrossProject;
        var accessibilityToken = matchSourceAccessibility
            ? GetAccessibilityToken(typeSymbol.DeclaredAccessibility)
            : SyntaxFactory.Token(SyntaxKind.PublicKeyword);

        var interfaceDeclaration = SyntaxFactory.InterfaceDeclaration(interfaceName)
            .AddModifiers(accessibilityToken)
            .WithMembers(SyntaxFactory.List(interfaceMembers));

        var (sourceUsings, qualifiedNamespaceUsings) = UsingDirectiveSynthesizer.SelectVisibleAliasUsings(
            sourceRoot, typeDeclaration, projector.ReferencedUsingAliases, projector.ReferencedUnqualifiedTypes,
            sourceSemanticModel, ct);
        var usings = UsingDirectiveSynthesizer.BuildUsingDirectives(
            sourceUsings, projector.RequiredNamespaces(string.IsNullOrWhiteSpace(namespaceName) ? null : namespaceName),
            preserveGlobalUsings: isCrossProject,
            destinationGlobalPlainNamespaces: destinationGlobalPlainNamespaces,
            sourceSemanticModel: sourceSemanticModel, ct: ct);
        var cleanUsings = SyntaxFactory.List(usings.Concat(qualifiedNamespaceUsings).Select(u => u.WithoutTrivia()));
        var externs = UsingDirectiveSynthesizer.BuildRequiredExternAliases(
            sourceRoot, typeDeclaration, interfaceMembers, cleanUsings);
        var destinationNamespace = ReceivingNamespaceFactory.Create(namespaceName, receivingOptions);
        MemberDeclarationSyntax wrappedMember = destinationNamespace is null
            ? interfaceDeclaration
            : destinationNamespace.WithMembers(SyntaxFactory.SingletonList<MemberDeclarationSyntax>(interfaceDeclaration));
        // Synthesized declarations have no original body layout to preserve.
        return SyntaxFactory.CompilationUnit().WithExterns(externs).WithUsings(cleanUsings)
            .WithMembers(SyntaxFactory.SingletonList(wrappedMember)).NormalizeWhitespace();
    }

    /// <summary>
    /// Maps a Roslyn <see cref="Accessibility"/> to a C# modifier token used on generated
    /// interface declarations. Mirrors <c>InterfaceExtractionService.GetAccessibilityToken</c>.
    /// </summary>
    private static SyntaxToken GetAccessibilityToken(Accessibility accessibility) => accessibility switch
    {
        Accessibility.Internal => SyntaxFactory.Token(SyntaxKind.InternalKeyword),
        Accessibility.ProtectedAndInternal => SyntaxFactory.Token(SyntaxKind.InternalKeyword),
        Accessibility.ProtectedOrInternal => SyntaxFactory.Token(SyntaxKind.InternalKeyword),
        _ => SyntaxFactory.Token(SyntaxKind.PublicKeyword),
    };

    private static async Task<Solution> EnsureSignatureReferencesAsync(
        Solution solution, ProjectId sourceProjectId, ProjectId receivingProjectId,
        IReadOnlyCollection<ITypeSymbol> signatureTypes, CancellationToken ct)
    {
        var sourceProject = solution.GetProject(sourceProjectId)
            ?? throw InvalidOperationErrors.Internal("Interface source project is unavailable.");
        foreach (var type in signatureTypes.OfType<INamedTypeSymbol>())
        {
            var definition = type.OriginalDefinition;
            var declaringDocument = definition.DeclaringSyntaxReferences
                .Select(reference => solution.GetDocument(reference.SyntaxTree))
                .FirstOrDefault(document => document is not null);
            if (declaringDocument is null)
            {
                var sourceDefinition = await SymbolFinder.FindSourceDefinitionAsync(definition, solution, ct).ConfigureAwait(false);
                declaringDocument = sourceDefinition?.DeclaringSyntaxReferences
                    .Select(reference => solution.GetDocument(reference.SyntaxTree))
                    .FirstOrDefault(document => document is not null);
            }

            if (declaringDocument is null || declaringDocument.Project.Id == receivingProjectId)
            {
                // Metadata references have no project owner to add; the dependent compile-gate
                // slice diagnoses missing external metadata. A receiver already owns its types.
                continue;
            }

            var receivingProject = solution.GetProject(receivingProjectId)
                ?? throw InvalidOperationErrors.Internal("Interface receiving project is unavailable.");
            var ownerProject = solution.GetProject(declaringDocument.Project.Id)!;
            if (ProjectGraphHelpers.WouldCreateProjectReferenceCycle(receivingProject, ownerProject))
            {
                throw new PublicInvalidOperationException(
                    $"Extracted signature type '{type.ToDisplayString()}' is owned by project '{ownerProject.Name}'; " +
                    $"project '{receivingProject.Name}' cannot reference it without a circular dependency.");
            }

            var sourceReference = sourceProject.ProjectReferences.FirstOrDefault(reference => reference.ProjectId == ownerProject.Id);
            var required = sourceReference is null
                ? new ProjectReference(ownerProject.Id)
                : new ProjectReference(ownerProject.Id, sourceReference.Aliases, sourceReference.EmbedInteropTypes);
            var existing = receivingProject.ProjectReferences.FirstOrDefault(reference => reference.ProjectId == ownerProject.Id);
            if (sourceReference is not null && existing is not null && existing.EmbedInteropTypes != sourceReference.EmbedInteropTypes)
            {
                throw new PublicInvalidOperationException(
                    $"Project reference from '{receivingProject.Name}' to '{ownerProject.Name}' has incompatible embedded interop metadata.");
            }

            solution = EnsureProjectReference(solution, receivingProjectId, required);
        }

        return solution;
    }

    internal static Solution EnsureProjectReference(Solution solution, ProjectId sourceProjectId, ProjectId targetProjectId) =>
        EnsureProjectReference(solution, sourceProjectId, new ProjectReference(targetProjectId));

    private static Solution EnsureProjectReference(Solution solution, ProjectId sourceProjectId, ProjectReference requiredReference)
    {
        var sourceProject = solution.GetProject(sourceProjectId)
            ?? throw InvalidOperationErrors.Internal("Source project was not found in the updated solution.");
        var targetProjectId = requiredReference.ProjectId;

        var existingReference = sourceProject.ProjectReferences.FirstOrDefault(reference => reference.ProjectId == targetProjectId);
        if (existingReference is not null)
        {
            if (existingReference.Aliases.IsDefaultOrEmpty && requiredReference.Aliases.IsDefaultOrEmpty)
            {
                return solution;
            }

            var aliases = existingReference.Aliases.IsDefaultOrEmpty
                ? ["global"]
                : existingReference.Aliases.ToArray();
            var requiredAliases = requiredReference.Aliases.IsDefaultOrEmpty
                ? ["global"]
                : requiredReference.Aliases.ToArray();
            var combined = aliases.Concat(requiredAliases).Distinct(StringComparer.Ordinal).ToImmutableArray();
            if (existingReference.Aliases.SequenceEqual(combined)) return solution;
            return solution.RemoveProjectReference(sourceProjectId, existingReference)
                .AddProjectReference(sourceProjectId, new ProjectReference(targetProjectId, combined, existingReference.EmbedInteropTypes));
        }

        var targetProject = solution.GetProject(targetProjectId)
            ?? throw InvalidOperationErrors.Internal("Target project was not found in the updated solution.");

        if (ProjectGraphHelpers.WouldCreateProjectReferenceCycle(sourceProject, targetProject))
        {
            throw new PublicInvalidOperationException(
                $"Adding project reference from '{sourceProject.Name}' to '{targetProject.Name}' would create a circular dependency.");
        }

        return solution.AddProjectReference(sourceProjectId, requiredReference);
    }

    private static async Task<(Solution Solution, DocumentId InterfaceDocumentId, Solution AfterRepin)> CreateInterfaceExtractionSolutionAsync(
        string workspaceId,
        ICompilationCache compilationCache,
        Solution solution,
        Document sourceDocument,
        CompilationUnitSyntax sourceRoot,
        TypeDeclarationSyntax typeDeclaration,
        INamedTypeSymbol typeSymbol,
        string interfaceName,
        string targetProjectName,
        CancellationToken ct)
    {
        var targetProject = ResolveProject(solution, targetProjectName);
        var targetProjectDirectory = Path.GetDirectoryName(targetProject.FilePath)
            ?? throw new InvalidOperationException("Target project must have a file path on disk.");
        var isCrossProject = targetProject.Id != sourceDocument.Project.Id;
        var (interfaceDirectory, namespaceName) = ResolveInterfaceDestination(
            sourceDocument.Project, targetProject, targetProjectDirectory, typeSymbol);

        await DetectExistingTypeConflictAsync(
            workspaceId, compilationCache, solution, namespaceName, interfaceName, ct).ConfigureAwait(false);

        // gh #765 — project members and collect required namespaces semantically (see
        // PreviewExtractInterfaceAsync). The DI-inversion path routes through here too.
        var nullableProjection = new InterfaceNullableProjection();
        var projector = await InterfaceMemberProjector.CreateAsync(sourceDocument, nullableProjection, targetProject, ct).ConfigureAwait(false);
        var destinationGlobalPlainNamespaces = await UsingDirectiveSynthesizer
            .GetProjectGlobalPlainNamespacesAsync(targetProject, ct).ConfigureAwait(false);
        var sourceSemanticModel = await sourceDocument.GetSemanticModelAsync(ct).ConfigureAwait(false)
            ?? throw InvalidOperationErrors.Internal("Source semantic model is unavailable.");
        var interfaceRoot = CreateInterfaceCompilationUnit(sourceRoot, typeDeclaration, typeSymbol, interfaceName, namespaceName, isCrossProject,
            ReceivingNamespaceFactory.RequireCSharpOptions(targetProject.ParseOptions), projector,
            destinationGlobalPlainNamespaces, sourceSemanticModel, ct);
        var interfaceFilePath = Path.Combine(interfaceDirectory, interfaceName + ".cs");
        if (File.Exists(interfaceFilePath))
        {
            throw new PublicInvalidOperationException(InterfaceFileCollisionCorrection);
        }

        // FORMAT-BUG-002 (dr-9-3-format-bug-002-destroys-source-formatting): do NOT
        // NormalizeWhitespace() the entire source compilation unit — that re-flows every node
        // in the file (collapses multi-line bodies, strips intentional spacing, reshuffles
        // indentation). The targeted `: IName\n{` edit keeps surrounding source layout. Mirrors
        // PreviewExtractInterfaceAsync: the interface document and project reference exist before
        // the base list is spelled, so it binds to the generated symbol.

        // Item #1 — pass folders so MSBuildWorkspace resolves the disk path consistently.
        var diInterfaceFolders = ProjectMetadataParser.ComputeDocumentFolders(targetProject.FilePath, interfaceFilePath);
        var interfaceDocumentId = DocumentId.CreateNewId(targetProject.Id);
        var updatedSolution = solution.AddDocument(
            interfaceDocumentId,
            interfaceName + ".cs",
            SourceText.From(interfaceRoot.ToFullString()),
            folders: diInterfaceFolders,
            filePath: interfaceFilePath);

        if (isCrossProject)
        {
            updatedSolution = EnsureProjectReference(updatedSolution, sourceDocument.Project.Id, targetProject.Id);
            updatedSolution = await EnsureSignatureReferencesAsync(
                updatedSolution, sourceDocument.Project.Id, targetProject.Id, projector.ReferencedTypes, ct).ConfigureAwait(false);
        }

        var (finished, afterRepin) = await ApplyGeneratedInterfaceAsync(
            updatedSolution, nullableProjection, interfaceDocumentId, interfaceRoot, sourceDocument, typeDeclaration, ct).ConfigureAwait(false);
        return (finished, interfaceDocumentId, afterRepin);
    }

    /// <summary>
    /// The one finishing step both cross-project producers share: decorate and language-check the generated interface document
    /// against the receiving project (before any token is stored), pin every reference the new interface's name would capture
    /// (<see cref="SiblingInterfaceRepin"/>), then spell the source type's base list against it.
    /// </summary>
    private static async Task<(Solution Solution, Solution AfterRepin)> ApplyGeneratedInterfaceAsync(
        Solution solution, InterfaceNullableProjection nullableProjection, DocumentId interfaceDocumentId,
        CompilationUnitSyntax interfaceRoot, Document sourceDocument, TypeDeclarationSyntax typeDeclaration, CancellationToken ct)
    {
        solution = await nullableProjection.ApplyAsync(solution.GetDocument(interfaceDocumentId)
            ?? throw InvalidOperationErrors.Internal("Generated interface document is unavailable."), interfaceRoot,
            ReceivingNamespaceFactory.RequireCSharpOptions(sourceDocument.Project.ParseOptions), ct).ConfigureAwait(false);
        var repin = await SiblingInterfaceRepin.RepinAsync(
            solution, interfaceDocumentId, sourceDocument.Id, typeDeclaration.Span, ct).ConfigureAwait(false);
        var withBaseList = await GeneratedInterfaceReference.AddToBaseListAsync(
            repin.Solution, sourceDocument.Id, repin.TypeMark, interfaceDocumentId, multilineContinuation: true, ct).ConfigureAwait(false);
        return (withBaseList, repin.Solution);
    }

}
