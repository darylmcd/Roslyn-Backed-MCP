# Multi-stage build for the Roslyn MCP Server
# Provides container-based isolation for untrusted workspaces (MSBuild evaluation risk).

# --- Build stage ---
FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
WORKDIR /src

COPY global.json Directory.Build.props Directory.Packages.props BannedSymbols.txt .editorconfig ./
COPY src/ src/
COPY analyzers/ analyzers/

# Restore and build the production graph with the host publish properties.
RUN dotnet publish src/RoslynMcp.Host.Stdio/RoslynMcp.Host.Stdio.csproj -c Release -o /app

# --- Runtime stage ---
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS runtime

# The full SDK is required at runtime because MSBuildWorkspace uses MSBuild for project evaluation.
# A smaller runtime-only image cannot load .sln/.csproj files.

# Run as non-root user for security hardening
RUN groupadd --system mcpuser && \
    useradd --system --gid mcpuser --create-home mcpuser

WORKDIR /app
COPY --from=build /app .

# Keep the image filesystem read-only; mount a workspace for MCP tools.
# docker run --rm -i --read-only --tmpfs /tmp:mode=1777 -v /path/to/workspace:/workspace -e ROSLYNMCP_SANCTIONED_ROOTS=/workspace roslynmcp
# The mounted workspace must be writable by mcpuser for restore and edit tools.
ENV DOTNET_EnableDiagnostics=0

USER mcpuser

ENTRYPOINT ["dotnet", "RoslynMcp.Host.Stdio.dll"]
