using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Text;
using Microsoft.Extensions.Logging;
using RoslynMcp.Core.Models;
using RoslynMcp.Core.Services;
using RoslynMcp.Roslyn.Helpers;

namespace RoslynMcp.Roslyn.Services;

/// <summary>
/// find-type-consumers-file-granularity-rollup: produces the per-file rollup that backs the
/// <c>find_type_consumers</c> MCP tool. Reuses <see cref="SymbolFinder.FindReferencesAsync"/>
/// (the same reference index already used by <see cref="ReferenceService"/>) and groups the
/// resulting reference sites by file path. Kinds are <c>using</c>, <c>ctor</c>, <c>inherit</c>,
/// <c>field</c>, <c>local</c>, <c>invocation</c>, and <c>other</c>. Invocation requires a type
/// qualifier on a static method call. Other kinds come from the site's syntactic context.
/// </summary>
public sealed class TypeConsumersService : ITypeConsumersService
{
    private readonly IWorkspaceManager _workspace;
    private readonly ICompilationCache _compilationCache;
    private readonly ILogger<TypeConsumersService> _logger;

    public TypeConsumersService(IWorkspaceManager workspace, ICompilationCache compilationCache, ILogger<TypeConsumersService> logger)
    {
        _workspace = workspace;
        _compilationCache = compilationCache;
        _logger = logger;
    }

    public async Task<(IReadOnlyList<TypeConsumerFileRollupDto> Items, int TotalCount)> FindTypeConsumersAsync(
        string workspaceId,
        string typeName,
        int limit,
        CancellationToken ct)
    {
        _logger.LogDebug("TypeConsumersService.FindTypeConsumersAsync: workspaceId={WorkspaceId} typeName={TypeName} limit={Limit}", workspaceId, typeName, limit);
        if (string.IsNullOrWhiteSpace(typeName))
        {
            throw new PublicArgumentException("typeName must be non-empty.", nameof(typeName));
        }
        if (limit < 1)
        {
            throw new PublicArgumentException("limit must be >= 1.", nameof(limit));
        }

        var solution = _workspace.GetCurrentSolution(workspaceId);
        var symbol = await ResolveTypeAsync(solution, workspaceId, _compilationCache, typeName, ct).ConfigureAwait(false)
            ?? throw new KeyNotFoundException(
                $"No type found matching '{typeName}'. Pass a fully qualified metadata name "
                + "(e.g. 'SampleLib.IAnimal') or a short type name; generic arity uses backtick "
                + "notation (e.g. 'List`1').");

        var references = await SymbolFinder.FindReferencesAsync(symbol, solution, ct).ConfigureAwait(false);
        var refLocations = references.SelectMany(r => r.Locations).ToList();
        if (refLocations.Count == 0)
        {
            return ([], 0);
        }

        // Keep one rollup per physical path, including sites from linked documents.
        var byFile = refLocations
            .Where(loc => loc.Location.IsInSource && loc.Document is not null)
            .GroupBy(loc => loc.Location.GetLineSpan().Path ?? string.Empty, StringComparer.Ordinal)
            .Where(g => !string.IsNullOrEmpty(g.Key))
            .ToList();

        var rollups = new List<TypeConsumerFileRollupDto>(byFile.Count);
        foreach (var group in byFile)
        {
            ct.ThrowIfCancellationRequested();
            var kindSet = new SortedSet<string>(StringComparer.Ordinal);
            var siteCount = 0;
            foreach (var documentGroup in group.GroupBy(loc => (loc.Document!.Id, loc.Location.SourceTree)))
            {
                var tree = documentGroup.Key.SourceTree;
                var root = tree?.GetRoot(ct);
                var document = documentGroup.First().Document!;
                Task<SemanticModel?>? modelTask = null;
                foreach (var loc in documentGroup)
                {
                    siteCount++;
                    var span = loc.Location.SourceSpan;
                    var node = root?.FindNode(span, findInsideTrivia: true, getInnermostNodeForTie: true);
                    var kind = ClassifySyntax(node);
                    if (kind is null)
                    {
                        modelTask ??= document.GetSemanticModelAsync(ct);
                        var model = await modelTask.ConfigureAwait(false);
                        kind = model is not null && model.SyntaxTree == tree && IsStaticMethodInvocation(node, span, model, ct)
                            ? "invocation"
                            : "other";
                    }
                    kindSet.Add(kind);
                }
            }

            rollups.Add(new TypeConsumerFileRollupDto(
                FilePath: group.Key,
                Kinds: kindSet.ToList(),
                Count: siteCount));
        }

        var items = rollups
            .OrderByDescending(r => r.Count)
            .ThenBy(r => r.FilePath, StringComparer.Ordinal)
            .Take(limit)
            .ToList();
        return (items, rollups.Count);
    }

    /// <summary>
    /// Resolves a type by either a fully qualified metadata name (fast path via
    /// <see cref="Compilation.GetTypeByMetadataName"/>) or a short/partial name (fallback via
    /// <see cref="SymbolFinder.FindDeclarationsAsync"/>). Returns the first match.
    /// </summary>
    private static async Task<INamedTypeSymbol?> ResolveTypeAsync(
        Solution solution, string workspaceId, ICompilationCache compilationCache, string typeName, CancellationToken ct)
    {
        // Fast path: try metadata name resolution against every project.
        foreach (var project in solution.Projects)
        {
            var compilation = await compilationCache.GetCompilationAsync(workspaceId, project, ct).ConfigureAwait(false);
            if (compilation is null) continue;
            var typeSymbol = compilation.GetTypeByMetadataName(typeName);
            if (typeSymbol is not null)
            {
                return typeSymbol;
            }
        }

        // Fallback: short-name lookup. Strip generic arity for the search query (Roslyn's
        // FindDeclarationsAsync matches on the bare identifier), then filter back to types
        // whose metadata name matches the original input.
        var searchName = StripArity(typeName);
        foreach (var project in solution.Projects)
        {
            var declarations = await SymbolFinder.FindDeclarationsAsync(project, searchName, ignoreCase: false, SymbolFilter.Type, ct).ConfigureAwait(false);
            var match = declarations
                .OfType<INamedTypeSymbol>()
                .FirstOrDefault(t => MatchesTypeName(t, typeName));
            if (match is not null)
            {
                return match;
            }
        }

        return null;
    }

    private static string StripArity(string typeName)
    {
        // "List`1" -> "List"; "Namespace.Foo`2" -> "Foo"
        var lastDot = typeName.LastIndexOf('.');
        var simple = lastDot >= 0 ? typeName[(lastDot + 1)..] : typeName;
        var backtick = simple.IndexOf('`');
        return backtick >= 0 ? simple[..backtick] : simple;
    }

    private static bool MatchesTypeName(INamedTypeSymbol type, string typeName)
    {
        // Accept either a fully qualified match (Namespace.Type or Namespace.Type`N) or a
        // bare-identifier match (Type / Type`N) so callers can pass a short name when the
        // short name is unambiguous.
        var metadataName = type.MetadataName; // includes `N for generics
        var fullyQualified = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)
            .Replace("global::", string.Empty, StringComparison.Ordinal);
        var fullyQualifiedMetadata = type.ContainingNamespace?.IsGlobalNamespace == false
            ? $"{type.ContainingNamespace.ToDisplayString()}.{metadataName}"
            : metadataName;

        return string.Equals(metadataName, typeName, StringComparison.Ordinal)
            || string.Equals(type.Name, typeName, StringComparison.Ordinal)
            || string.Equals(fullyQualifiedMetadata, typeName, StringComparison.Ordinal)
            || string.Equals(fullyQualified, typeName, StringComparison.Ordinal);
    }

    /// <summary>
    /// Classifies a single reference site by walking the syntax-node ancestor chain.
    /// Returns null when a member access requires semantic classification.
    /// </summary>
    private static string? ClassifySyntax(SyntaxNode? node)
    {
        if (node is null) return "other";

        // Walk through type-name wrappers (qualified names, nullable, array, generic name) so
        // the classifier sees the surrounding declaration context rather than the bare token.
        var current = node;
        while (current.Parent is QualifiedNameSyntax
               or AliasQualifiedNameSyntax
               or NullableTypeSyntax
               or ArrayTypeSyntax
               or GenericNameSyntax
               or TypeArgumentListSyntax)
        {
            current = current.Parent;
        }

        for (var ancestor = current; ancestor is not null; ancestor = ancestor.Parent)
        {
            switch (ancestor)
            {
                case UsingDirectiveSyntax:
                    return "using";
                case ObjectCreationExpressionSyntax:
                case ImplicitObjectCreationExpressionSyntax:
                    return "ctor";
                case BaseTypeSyntax:
                case BaseListSyntax:
                    return "inherit";
                case FieldDeclarationSyntax:
                case EventFieldDeclarationSyntax:
                    return "field";
                case LocalDeclarationStatementSyntax:
                    return "local";
                case MemberAccessExpressionSyntax:
                    return null;
                // Stop walking once we leave a member declaration boundary so a nested type
                // reference inside a method body does not bubble up to its containing field
                // initializer or class declaration accidentally.
                case MemberDeclarationSyntax when ancestor is not BaseTypeDeclarationSyntax:
                    return "other";
            }
        }

        return "other";
    }

    private static bool IsStaticMethodInvocation(
        SyntaxNode? reference, TextSpan span, SemanticModel model, CancellationToken ct)
    {
        ExpressionSyntax? qualifier = reference switch
        {
            SimpleNameSyntax name when name.Identifier.Span == span => name,
            PredefinedTypeSyntax predefined when predefined.Keyword.Span == span => predefined,
            _ => null,
        };
        if (qualifier is null)
        {
            return false;
        }

        // Bind the named qualifier as a whole when the reference is its rightmost name.
        qualifier = qualifier.Parent switch
        {
            AliasQualifiedNameSyntax alias when alias.Name == qualifier => alias,
            QualifiedNameSyntax qualified when qualified.Right == qualifier => qualified,
            MemberAccessExpressionSyntax access when access.Name == qualifier => access,
            _ => qualifier,
        };
        if (!IsNamedTypeQualifier(qualifier, model, ct))
        {
            return false;
        }

        // Follow only type qualification. A value member consumes the qualifying reference,
        // even if the value is later called or used as a receiver.
        while (true)
        {
            if (qualifier.Parent is QualifiedNameSyntax qualified && qualified.Left == qualifier
                && IsNamedTypeQualifier(qualified, model, ct))
            {
                qualifier = qualified;
                continue;
            }
            if (qualifier.Parent is not MemberAccessExpressionSyntax member || member.Expression != qualifier)
            {
                return false;
            }
            if (IsNamedTypeQualifier(member, model, ct))
            {
                qualifier = member;
                continue;
            }
            if (member.Parent is not InvocationExpressionSyntax call || call.Expression != member)
            {
                return false;
            }

            return model.GetOperation(call, ct) switch
            {
                IInvocationOperation { TargetMethod.IsStatic: true } => true,
                // A dynamic argument can defer overload resolution on a static method group.
                IDynamicInvocationOperation { Operation: IDynamicMemberReferenceOperation } =>
                    model.GetMemberGroup(member, ct).OfType<IMethodSymbol>().Any(method => method.IsStatic),
                _ => false,
            };
        }
    }

    private static bool IsNamedTypeQualifier(ExpressionSyntax syntax, SemanticModel model, CancellationToken ct)
    {
        var symbol = syntax is PredefinedTypeSyntax
            ? model.GetTypeInfo(syntax, ct).Type
            : model.GetSymbolInfo(syntax, ct).Symbol;
        return symbol is INamedTypeSymbol { TypeKind: not TypeKind.Error };
    }
}
