using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;
using RoslynMcp.Core.Services;
using RoslynMcp.Host.Stdio.Security;
using RoslynMcp.Roslyn.Services;

namespace RoslynMcp.Host.Stdio.Tools;

/// <summary>
/// Validates requested workspace paths against the server's configured sanctioned-root boundary.
/// </summary>
/// <remarks>
/// The configured boundary is always authoritative. An empty configured boundary rejects access
/// unless <see cref="SecurityOptions.PathValidationFailOpen"/> is explicitly enabled. Symlinks and
/// junctions are resolved component-by-component before comparison.
/// </remarks>
internal static class ClientRootPathValidator
{
    private static readonly object _sanctionedRootBoundaryRefusalMarkerKey = new();
    private static readonly object _sanctionedRootBoundaryRefusalMarkerValue = new();

    /// <summary>
    /// Verifies that <paramref name="path"/> is located under a configured sanctioned root.
    /// </summary>
    /// <param name="server">The active server, used only to resolve registered security options.</param>
    /// <param name="path">The file-system path to validate.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="logger">Optional logger for diagnostics.</param>
    /// <param name="securityOptions">Explicit options override, primarily for direct tests.</param>
    /// <param name="expandSanctionedRoots">
    /// Requests acceptance under the immediate parent of a configured root. This takes effect only
    /// when the server-owned <see cref="SecurityOptions.AllowRootExpansion"/> option is also true;
    /// when the parent is a filesystem root (<c>D:\</c>, <c>/</c>) only siblings named
    /// <c>&lt;rootName&gt;-&lt;suffix&gt;</c> are accepted, never the whole drive.
    /// </param>
    /// <returns>
    /// The boundary-canonicalized (fully link-resolved) form of <paramref name="path"/>. Callers that
    /// go on to write to the validated location MUST persist to this returned value rather than to the
    /// client-supplied string: re-walking the original path at write time re-resolves every symlink and
    /// junction component, so an attacker who swaps a link between validation and write can redirect
    /// the bytes outside the boundary (<c>path-boundary-link-swap-toctou</c>). Pinning the canonical
    /// target closes that validation-to-use window.
    /// </returns>
    /// <exception cref="ArgumentException">
    /// Thrown when no configured boundary exists in fail-closed mode, or the requested path falls
    /// outside the configured boundary (caller denials).
    /// </exception>
    /// <exception cref="PublicInvalidOperationException">
    /// Thrown for server-side faults: a configured sanctioned root that cannot be canonicalized. The
    /// cause is preserved as the inner exception and never reaches the client.
    /// </exception>
    public static Task<string> ValidatePathAgainstRootsAsync(
        McpServer? server,
        string path,
        CancellationToken ct,
        ILogger? logger = null,
        SecurityOptions? securityOptions = null,
        bool expandSanctionedRoots = false)
    {
        ct.ThrowIfCancellationRequested();
        var options = ConfiguredRootBoundary.ResolveOptions(server, securityOptions);
        return Task.Run(
            () => ValidatePath(
                path,
                options,
                expandSanctionedRoots && options.AllowRootExpansion,
                logger),
            ct);
    }

    /// <summary>
    /// Validates <paramref name="path"/> and returns its canonical link-resolved form.
    /// </summary>
    private static string ValidatePath(
        string path,
        SecurityOptions options,
        bool expandSanctionedRoots,
        ILogger? logger)
    {
        var configuredRoots = ConfiguredRootBoundary.GetCanonicalRoots(options);
        if (configuredRoots.Count == 0)
        {
            // Fail-closed throws inside the helper; the fail-open branch still owes the caller a
            // usable canonical target, so resolve it here rather than returning an empty string.
            HandleMissingConfiguration(path, options.PathValidationFailOpen, logger);
            return ResolvePath(path);
        }

        var canonicalPath = ResolvePath(path);
        if (!ConfiguredRootBoundary.IsPathAllowed(
                canonicalPath,
                configuredRoots,
                expandSanctionedRoots))
        {
            throw CreateSanctionedRootBoundaryRefusal();
        }

        return canonicalPath;
    }

    private static void HandleMissingConfiguration(
        string path,
        bool failOpen,
        ILogger? logger)
    {
        if (failOpen)
        {
            logger?.LogWarning(
                "No sanctioned roots are configured for path '{Path}' — allowing access because " +
                "fail-open is explicitly enabled",
                path);
            return;
        }

        logger?.LogWarning(
            "No sanctioned roots are configured for path '{Path}' — rejecting access (fail-closed)",
            path);
        // Server-authored and path-free, so ToolErrorHandler returns it verbatim instead of the
        // generic "Parameter 'path' is invalid" template; the path stays in the server-side log only.
        throw new PublicArgumentException(MissingConfigurationRefusalMessage, nameof(path));
    }

    private const string MissingConfigurationRefusalMessage =
        "Path validation failed: no sanctioned roots are configured. " +
        "Configure ROSLYNMCP_SANCTIONED_ROOTS or explicitly set " +
        "ROSLYNMCP_PATH_VALIDATION_FAIL_OPEN=true for compatibility.";

    internal static Task<string> ResolvePathAsync(string path, CancellationToken ct) =>
        Task.Run(() => ResolvePath(path), ct);

    internal static bool IsPathUnderAnyRoot(
        string fullPath,
        IReadOnlyList<string> rootPaths,
        bool expandSanctionedRoots) =>
        ConfiguredRootBoundary.IsPathUnderAnyRoot(fullPath, rootPaths, expandSanctionedRoots);

    internal static string ResolvePath(string path) =>
        ConfiguredRootBoundary.ResolvePath(path);

    internal const string SanctionedRootBoundaryRefusalMessage =
        "The requested path is outside the configured sanctioned-root boundary.";

    internal static bool IsSanctionedRootBoundaryRefusal(ArgumentException exception) =>
        exception.GetType() == typeof(ArgumentException) &&
        ReferenceEquals(
            exception.Data[_sanctionedRootBoundaryRefusalMarkerKey],
            _sanctionedRootBoundaryRefusalMarkerValue);

    private static ArgumentException CreateSanctionedRootBoundaryRefusal()
    {
        var exception = ArgumentErrors.Redacted("path", SanctionedRootBoundaryRefusalMessage);
        exception.Data[_sanctionedRootBoundaryRefusalMarkerKey] = _sanctionedRootBoundaryRefusalMarkerValue;
        return exception;
    }
}
