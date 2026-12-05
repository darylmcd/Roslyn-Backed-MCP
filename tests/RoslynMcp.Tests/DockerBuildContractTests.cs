using System.Text.Json;
using System.Xml.Linq;

namespace RoslynMcp.Tests;

[TestClass]
public sealed class DockerBuildContractTests
{
    private const string _hostProjectFile = "RoslynMcp.Host.Stdio.csproj";

    [TestMethod]
    public void BuildStageSdkMatchesGlobalJson()
    {
        var root = TestFixtureFileSystem.FindRepositoryRoot();
        using var globalJson = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "global.json")));
        var sdkVersion = Version.Parse(globalJson.RootElement.GetProperty("sdk").GetProperty("version").GetString()!);
        var image = ReadBuildStage(root)[0][1];

        Assert.AreEqual($"mcr.microsoft.com/dotnet/sdk:{sdkVersion.Major}.{sdkVersion.Minor}", image,
            "The Docker build stage must use the SDK release band required by global.json.");
    }

    [TestMethod]
    public void BuildStagePublishesOnlyTheHostWithRestoreEnabled()
    {
        var root = TestFixtureFileSystem.FindRepositoryRoot();
        var stage = ReadBuildStage(root);
        var sdkCommands = stage.Where(IsDotnetCommand).ToArray();
        Assert.HasCount(1, sdkCommands, "Publish must restore and build the host graph without separate solution commands.");

        var host = FindHostProject(root);
        var publish = sdkCommands[0];
        Assert.IsTrue(IsPublish(publish) && publish.Length >= 4 && publish[3] == host,
            $"The Docker build must publish {host}.");
        Assert.IsFalse(publish.Contains("--no-restore") || publish.Contains("--no-build"),
            "The publish must restore and build with its own publish properties.");
    }

    [TestMethod]
    public void BuildStageCopiesHostGraphInputsBeforePublish()
    {
        var root = TestFixtureFileSystem.FindRepositoryRoot();
        var stage = ReadBuildStage(root);
        Assert.IsTrue(stage.Any(IsPublish), "The build stage must contain a direct dotnet publish command.");

        var copiedFiles = new HashSet<string>(StringComparer.Ordinal);
        var copiedDirectories = new List<string>();
        foreach (var copy in stage.TakeWhile(line => !IsPublish(line)).Where(line => line[0] == "COPY"))
        {
            Assert.IsTrue(copy.Length >= 3 && copy[^1].EndsWith('/') && copy.Skip(1).All(IsLiteralCopyPath),
                $"Expected a shell-form COPY with literal relative sources and a directory destination: {string.Join(' ', copy)}");

            var destination = copy[^1] == "./" ? string.Empty : copy[^1];
            foreach (var source in copy[1..^1])
            {
                var sourcePath = source.TrimEnd('/');
                if (Directory.Exists(Path.Combine(root, sourcePath)))
                {
                    // Docker copies a directory's contents into the destination directory.
                    if (destination == sourcePath + "/")
                        copiedDirectories.Add(destination);
                }
                else if (sourcePath == destination + sourcePath.Split('/')[^1])
                {
                    copiedFiles.Add(sourcePath);
                }
            }
        }

        var required = new SortedSet<string>(StringComparer.Ordinal)
        {
            "global.json", "Directory.Build.props", "Directory.Packages.props",
            // The root and src Directory.Build.props files each pass a banned-symbol list to the compiler.
            "BannedSymbols.txt", "src/BannedSymbols.txt"
        };
        var projects = new Queue<string>();
        projects.Enqueue(FindHostProject(root));
        while (projects.TryDequeue(out var project))
        {
            if (!required.Add(project))
                continue;

            var projectPath = Path.Combine(root, project);
            var directory = Path.GetDirectoryName(projectPath)!;
            foreach (var reference in XDocument.Load(projectPath).Descendants("ProjectReference"))
            {
                var include = reference.Attribute("Include")?.Value;
                Assert.IsNotNull(include, $"Expected a literal ProjectReference Include in {project}.");
                projects.Enqueue(GetRelativePath(root, Path.GetFullPath(include.Replace('\\', '/'), directory)));
            }

            for (var ancestor = new DirectoryInfo(directory); ancestor is not null; ancestor = ancestor.Parent)
            {
                foreach (var name in new[] { "Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props", ".editorconfig", ".globalconfig" })
                {
                    var path = Path.Combine(ancestor.FullName, name);
                    if (File.Exists(path))
                        required.Add(GetRelativePath(root, path));
                }

                if (Path.GetRelativePath(root, ancestor.FullName) == ".")
                    break;
            }
        }

        var missing = required.Where(path => !copiedFiles.Contains(path)
            && !copiedDirectories.Any(directory => path.StartsWith(directory, StringComparison.Ordinal))).ToArray();
        Assert.IsEmpty(missing, $"Missing path-preserving COPY before publish: {string.Join(", ", missing)}");
    }

    private static string FindHostProject(string root) =>
        XDocument.Load(Path.Combine(root, "RoslynMcp.slnx")).Descendants("Project")
            .Select(project => project.Attribute("Path")!.Value.Replace('\\', '/'))
            .Single(path => Path.GetFileName(path) == _hostProjectFile);

    private static string GetRelativePath(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
        Assert.IsFalse(Path.IsPathRooted(relative) || relative.StartsWith("../", StringComparison.Ordinal),
            $"The Docker host graph must stay within the repository: {path}");
        return relative;
    }

    private static string[][] ReadBuildStage(string root)
    {
        var instructions = File.ReadLines(Path.Combine(root, "Dockerfile"))
            .Select(line => line.Trim())
            .Where(line => line.Length > 0 && !line.StartsWith('#'))
            .Select(line => line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
            .ToArray();
        Assert.IsTrue(instructions[0] is ["FROM", _, "AS", "build"],
            "Expected the Dockerfile to start with a named build stage.");
        return instructions.Take(1).Concat(instructions.Skip(1).TakeWhile(line => line[0] != "FROM")).ToArray();
    }

    private static bool IsDotnetCommand(string[] line) => line is ["RUN", "dotnet", ..];

    private static bool IsPublish(string[] line) => line is ["RUN", "dotnet", "publish", ..];

    private static bool IsLiteralCopyPath(string path) => path == "./"
        || path.TrimEnd('/').Split('/').All(segment => segment.Length > 0 && segment is not "." and not ".."
            && segment.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '-' or '_'));
}
