using System.Text.Json;
using System.Xml.Linq;
using RoslynMcp.Core.Services;
using RoslynMcp.Host.Stdio.Tools;
using RoslynMcp.Tests.Helpers;

namespace RoslynMcp.Tests;

[TestClass]
public sealed class CrossProjectRefactoringIntegrationTests : InterfaceRouteTestBase
{
    [ClassInitialize]
    public static void ClassInit(TestContext _)
    {
        InitializeServices();
    }

    [ClassCleanup]
    public static void ClassCleanup()
    {
        DisposeServices();
    }

    [TestMethod]
    public async Task Extract_Interface_Preview_And_Apply_Creates_Interface_File_And_Project_Reference()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        AddProjectToCopiedSolution(workspace.RootPath, "Contracts", "net10.0");
        var sourceFilePath = workspace.GetPath("SampleLib", "AnimalService.cs");
        var sourceProjectFilePath = workspace.GetPath("SampleLib", "SampleLib.csproj");
        var interfaceFilePath = workspace.GetPath("Contracts", "IAnimalService.cs");
        UseAcyclicAnimalServiceSignature(workspace);
        await workspace.LoadAsync(CancellationToken.None);

        var preview = await CrossProjectRefactoringService.PreviewExtractInterfaceAsync(
            workspace.WorkspaceId,
            sourceFilePath,
            "AnimalService",
            "IAnimalService",
            "Contracts",
            CancellationToken.None);

        await TestInfrastructure.InterfaceExtractionTestContext.AssertCompilesAsync(PreviewStore.Retrieve(preview.PreviewToken)!.Value.ModifiedSolution);
        var applyResult = await RefactoringService.ApplyRefactoringAsync(preview.PreviewToken, "test_apply", CancellationToken.None);
        Assert.IsTrue(applyResult.Success, applyResult.Error);
        Assert.IsTrue(File.Exists(interfaceFilePath));

        var sourceContents = await File.ReadAllTextAsync(sourceFilePath, CancellationToken.None);
        Assert.IsTrue(sourceContents.Contains("IAnimalService", StringComparison.Ordinal));

        var projectXml = XDocument.Load(sourceProjectFilePath);
        Assert.IsTrue(projectXml.Descendants("ProjectReference").Any(element =>
            string.Equals(Path.GetFileName((string?)element.Attribute("Include")), "Contracts.csproj", StringComparison.OrdinalIgnoreCase)));
    }

    [TestMethod]
    public async Task Extract_Interface_Apply_Writes_Properly_Indented_ItemGroup_For_New_Project_Reference()
    {
        // Regression for refactoringservice-god-class-decomposition (item 1): RefactoringService
        // previously carried a private GetOrCreateItemGroup that appended a fresh <ItemGroup> via
        // `document.Root?.Add(itemGroup)` with NO trivia, producing collapsed on-disk XML —
        // `...</PropertyGroup>\n<ItemGroup>...</ItemGroup></Project>` with the ItemGroup at column 0
        // and `</Project>` glued onto `</ItemGroup>`. The consolidated
        // OrchestrationMsBuildXml.GetOrCreateItemGroup splices the new element with matching
        // indent + line-ending trivia (AppendRootChildWithFormatting). SampleLib.csproj ships with
        // NO existing ProjectReference ItemGroup, so this apply exercises the new-ItemGroup path.
        await using var workspace = CreateIsolatedWorkspaceCopy();
        AddProjectToCopiedSolution(workspace.RootPath, "Contracts", "net10.0");
        var sourceFilePath = workspace.GetPath("SampleLib", "AnimalService.cs");
        var sourceProjectFilePath = workspace.GetPath("SampleLib", "SampleLib.csproj");
        UseAcyclicAnimalServiceSignature(workspace);
        await workspace.LoadAsync(CancellationToken.None);

        var preview = await CrossProjectRefactoringService.PreviewExtractInterfaceAsync(
            workspace.WorkspaceId,
            sourceFilePath,
            "AnimalService",
            "IAnimalService",
            "Contracts",
            CancellationToken.None);

        var applyResult = await RefactoringService.ApplyRefactoringAsync(preview.PreviewToken, "test_apply", CancellationToken.None);
        Assert.IsTrue(applyResult.Success, applyResult.Error);

        var rawProjectXml = await File.ReadAllTextAsync(sourceProjectFilePath, CancellationToken.None);
        var normalized = rawProjectXml.Replace("\r\n", "\n", StringComparison.Ordinal);

        // (1) The freshly-created ItemGroup must be on its own indented line, not appended at
        //     column 0 as the private-dup helper did.
        StringAssert.Contains(
            normalized,
            "\n  <ItemGroup>",
            $"New ProjectReference ItemGroup must be spliced on its own indented line.\nFile contents:\n{rawProjectXml}");

        // (2) The closing </ItemGroup> must not be glued directly onto </Project> — the latent
        //     formatting bug the private dup lacked a fix for.
        Assert.IsFalse(
            normalized.Contains("</ItemGroup></Project>", StringComparison.Ordinal),
            $"Closing </ItemGroup> must not be glued onto </Project>.\nFile contents:\n{rawProjectXml}");

        // (3) The reference itself must be present and target the new project.
        var projectXml = XDocument.Parse(rawProjectXml);
        Assert.IsTrue(projectXml.Descendants("ProjectReference").Any(element =>
            string.Equals(Path.GetFileName((string?)element.Attribute("Include")), "Contracts.csproj", StringComparison.OrdinalIgnoreCase)));
    }

    [TestMethod]
    public async Task Move_Type_To_Project_Preview_And_Apply_Moves_File_And_Adds_Project_Reference()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        AddProjectToCopiedSolution(workspace.RootPath, "AnimalsShared", "net10.0");
        var sourceFilePath = workspace.GetPath("SampleLib", "Dog.cs");
        var targetFilePath = workspace.GetPath("AnimalsShared", "Dog.cs");
        var sourceProjectFilePath = workspace.GetPath("SampleLib", "SampleLib.csproj");
        await workspace.LoadAsync(CancellationToken.None);

        var preview = await CrossProjectRefactoringService.PreviewMoveTypeToProjectAsync(
            workspace.WorkspaceId,
            sourceFilePath,
            "Dog",
            "AnimalsShared",
            null,
            CancellationToken.None,
            preserveNamespace: false);

        var applyResult = await RefactoringService.ApplyRefactoringAsync(preview.PreviewToken, "test_apply", CancellationToken.None);
        Assert.IsTrue(applyResult.Success, applyResult.Error);
        Assert.IsFalse(File.Exists(sourceFilePath));
        Assert.IsTrue(File.Exists(targetFilePath));

        var movedText = await File.ReadAllTextAsync(targetFilePath, CancellationToken.None);
        StringAssert.Contains(movedText, "namespace AnimalsShared");

        var projectXml = XDocument.Load(sourceProjectFilePath);
        Assert.IsTrue(projectXml.Descendants("ProjectReference").Any(element =>
            string.Equals(Path.GetFileName((string?)element.Attribute("Include")), "AnimalsShared.csproj", StringComparison.OrdinalIgnoreCase)));
    }

    [TestMethod]
    public async Task Move_Type_To_Project_PreserveNamespace_Keeps_Source_Namespace()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        AddProjectToCopiedSolution(workspace.RootPath, "AnimalsShared", "net10.0");
        var sourceFilePath = workspace.GetPath("SampleLib", "Dog.cs");
        var targetFilePath = workspace.GetPath("AnimalsShared", "Dog.cs");
        await workspace.LoadAsync(CancellationToken.None);

        var preview = await CrossProjectRefactoringService.PreviewMoveTypeToProjectAsync(
            workspace.WorkspaceId,
            sourceFilePath,
            "Dog",
            "AnimalsShared",
            null,
            CancellationToken.None,
            preserveNamespace: true);

        var applyResult = await RefactoringService.ApplyRefactoringAsync(preview.PreviewToken, "test_apply", CancellationToken.None);
        Assert.IsTrue(applyResult.Success, applyResult.Error);
        var movedText = await File.ReadAllTextAsync(targetFilePath, CancellationToken.None);
        StringAssert.Contains(movedText, "namespace SampleLib");
    }

    /// <summary>
    /// Regression (relocation-source-delete-preserves-other-members, same mechanism): the
    /// source-delete decision counted only the members of the namespace and compilation unit, so
    /// an assembly attribute or <c>#if</c>-disabled declaration left behind in the source file was
    /// deleted with it, while a sole type in the global namespace left an empty file behind. The
    /// decision now shares <c>NamespaceMemberClassifier.HasRemainingContent</c> with the namespace
    /// relocation.
    /// </summary>
    [TestMethod]
    [DataRow("namespace Original;\n\npublic class Moved { }\n", true, null, DisplayName = "sole type: file removed")]
    [DataRow("public class Moved { }\n", true, null, DisplayName = "sole type in the global namespace: file removed")]
    [DataRow("namespace Original;\n\npublic class Moved { }\n\n#if NEVER\npublic enum Keep { A }\n#endif\n", false, null,
        DisplayName = "disabled declaration after the moved type: file kept")]
    [DataRow("[assembly: System.Reflection.AssemblyMetadata(\"keep\", \"1\")]\n\nnamespace Original;\n\npublic class Moved { }\n", false, null,
        DisplayName = "assembly attribute: file kept")]
    // Disabled text directly above the moved type is that type's leading trivia: it travels with
    // the declaration (and is not lost), so nothing remains in the source file.
    [DataRow("namespace Original;\n\n#if NEVER\npublic enum Keep { A }\n#endif\npublic class Moved { }\n", true, "enum Keep",
        DisplayName = "disabled declaration before the moved type travels with it: file removed")]
    public async Task Move_Type_To_Project_Preview_Removes_The_Source_File_Only_When_Nothing_Remains(
        string source, bool expectedSourceRemoved, string? expectedTargetText)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        AddProjectToCopiedSolution(workspace.RootPath, "AnimalsShared", "net10.0");
        var fixtureDir = Path.Combine(workspace.GetPath("SampleLib"), "MoveKeepFixture");
        Directory.CreateDirectory(fixtureDir);
        var sourceFilePath = Path.Combine(fixtureDir, "Source.cs");
        await File.WriteAllTextAsync(sourceFilePath, source, CancellationToken.None);
        await workspace.LoadAsync(CancellationToken.None);

        var preview = await CrossProjectRefactoringService.PreviewMoveTypeToProjectAsync(
            workspace.WorkspaceId,
            sourceFilePath,
            "Moved",
            "AnimalsShared",
            null,
            CancellationToken.None,
            preserveNamespace: false);

        var modified = PreviewStore.Retrieve(preview.PreviewToken)!.Value.ModifiedSolution;
        var sourceDocument = modified.Projects.SelectMany(p => p.Documents)
            .SingleOrDefault(d => string.Equals(d.FilePath, sourceFilePath, StringComparison.OrdinalIgnoreCase));
        if (expectedSourceRemoved)
        {
            Assert.IsNull(sourceDocument, "nothing but trivia remains, so the source file must be removed");
        }
        else
        {
            Assert.IsNotNull(sourceDocument, "the source file still holds content and must survive the move");
            var text = (await sourceDocument.GetTextAsync(CancellationToken.None)).ToString();
            Assert.IsFalse(text.Contains("Moved", StringComparison.Ordinal), $"The moved type must leave the source file:\n{text}");
            Assert.IsTrue(
                text.Contains("enum Keep", StringComparison.Ordinal) || text.Contains("AssemblyMetadata", StringComparison.Ordinal),
                $"The retained content is gone:\n{text}");
        }

        if (expectedTargetText is not null)
        {
            var targetDocument = modified.Projects.Single(p => p.Name == "AnimalsShared").Documents.Single(d => d.Name == "Source.cs");
            var targetText = (await targetDocument.GetTextAsync(CancellationToken.None)).ToString();
            StringAssert.Contains(targetText, expectedTargetText, $"The leading disabled text must travel with the moved type:\n{targetText}");
        }
    }

    private const string MoveKindFixtureDirectory = "MoveEnumDelegateFixture";

    private const string EnumConsumer =
        "using Old;\nnamespace Consumers;\n\npublic static class UsesSelected\n{\n    public static bool Check() { Selected s = Selected.A; return s == Selected.B; }\n}\n";

    private const string DelegateConsumer =
        "using Old;\nnamespace Consumers;\n\npublic static class UsesSelected\n{\n    public static int Check() { Selected h = Twice; return h(2); }\n    private static int Twice(int x) => x * 2;\n}\n";

    /// <summary>
    /// Regression (relocation-support-enum-delegate-move-to-project): the move route looked the selection up among
    /// <c>TypeDeclarationSyntax</c> only, so an enum or delegate was refused with "type-kind ... not supported".
    /// With <c>preserveNamespace: true</c> the type keeps its namespace, so a consumer in the source project
    /// compiles through the project reference the move adds (the tool never rewrites consumers, for any kind).
    /// </summary>
    [TestMethod]
    [DataRow("public enum Selected { A, B }", true, "block")]
    [DataRow("public enum Selected { A, B }", true, "file-scoped")]
    [DataRow("public enum Selected { A, B }", true, "sole")]
    [DataRow("public enum Selected { A, B }", true, "documented")]
    [DataRow("public enum Selected { A, B }", true, "conditional")]
    [DataRow("public delegate int Selected(int x);", false, "block")]
    [DataRow("public delegate int Selected(int x);", false, "file-scoped")]
    [DataRow("public delegate int Selected(int x);", false, "sole")]
    [DataRow("public delegate int Selected(int x);", false, "documented")]
    [DataRow("public delegate int Selected(int x);", false, "conditional")]
    public async Task Move_Type_To_Project_Preview_Moves_An_Enum_Or_Delegate_And_Consumers_Still_Compile(
        string declaration, bool isEnum, string shape)
    {
        var decorated = shape switch
        {
            "documented" => "/// <summary>The moved type.</summary>\n    " + declaration,
            "conditional" => "#if !NEVER_DEFINED\n    " + declaration + "\n#endif",
            _ => declaration,
        };
        var source = shape switch
        {
            "block" => $"namespace Old\n{{\n    {declaration}\n\n    public class Keep {{ }}\n}}\n",
            "file-scoped" => $"namespace Old;\n\n{declaration}\n\npublic class Keep {{ }}\n",
            "sole" => $"namespace Old;\n\n{declaration}\n",
            _ => $"namespace Old;\n\n{decorated}\n\npublic class Keep {{ }}\n",
        };
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var (sourcePath, consumerPath) = await PrepareMoveFixtureAsync(workspace, source, isEnum ? EnumConsumer : DelegateConsumer);
        var targetPath = workspace.GetPath("AnimalsShared", "Source.cs");

        var preview = await CrossProjectRefactoringService.PreviewMoveTypeToProjectAsync(
            workspace.WorkspaceId, sourcePath, "Selected", "AnimalsShared", null, CancellationToken.None, preserveNamespace: true);

        var modified = PreviewStore.Retrieve(preview.PreviewToken)!.Value.ModifiedSolution;
        var target = modified.Projects.Single(p => p.Name == "AnimalsShared").Documents
            .Single(d => string.Equals(d.FilePath, targetPath, StringComparison.OrdinalIgnoreCase));
        var targetText = (await target.GetTextAsync(CancellationToken.None)).ToString();
        StringAssert.Contains(targetText, declaration);
        StringAssert.Contains(targetText, "namespace Old");
        Assert.IsFalse(targetText.Contains("Keep", StringComparison.Ordinal), targetText);

        var sourceDocument = modified.Projects.SelectMany(p => p.Documents)
            .SingleOrDefault(d => string.Equals(d.FilePath, sourcePath, StringComparison.OrdinalIgnoreCase));
        if (shape == "sole")
        {
            Assert.IsNull(sourceDocument, "the moved type was the sole member, so the source file is removed");
        }
        else
        {
            Assert.IsNotNull(sourceDocument);
            var sourceText = (await sourceDocument.GetTextAsync(CancellationToken.None)).ToString();
            Assert.IsFalse(sourceText.Contains("Selected", StringComparison.Ordinal), sourceText);
            StringAssert.Contains(sourceText, "class Keep");
        }

        var errors = await CompileErrorsInAsync(modified, sourcePath, consumerPath, targetPath);
        Assert.AreEqual(0, errors.Count, $"The previewed solution must compile. Errors:\n{string.Join("\n", errors)}\n{targetText}");
        var moved = (await modified.Projects.Single(p => p.Name == "AnimalsShared").GetCompilationAsync(CancellationToken.None))!
            .GetTypeByMetadataName("Old.Selected");
        Assert.IsNotNull(moved, "the type must now be declared in AnimalsShared");
        Assert.IsTrue(modified.Projects.Single(p => p.Name == "SampleLib").AllProjectReferences
            .Any(r => r.ProjectId == modified.Projects.Single(p => p.Name == "AnimalsShared").Id));
    }

    [TestMethod]
    public async Task Move_Type_To_Project_Preview_Applies_An_Enum_To_Disk()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var (sourcePath, _) = await PrepareMoveFixtureAsync(
            workspace, "namespace Old;\n\npublic enum Selected { A, B }\n\npublic class Keep { }\n", EnumConsumer);
        var targetPath = workspace.GetPath("AnimalsShared", "Source.cs");

        var preview = await CrossProjectRefactoringService.PreviewMoveTypeToProjectAsync(
            workspace.WorkspaceId, sourcePath, "Selected", "AnimalsShared", null, CancellationToken.None, preserveNamespace: true);
        var applyResult = await RefactoringService.ApplyRefactoringAsync(preview.PreviewToken, "test_apply", CancellationToken.None);

        Assert.IsTrue(applyResult.Success, applyResult.Error);
        StringAssert.Contains(await File.ReadAllTextAsync(targetPath, CancellationToken.None), "public enum Selected");
        Assert.IsFalse((await File.ReadAllTextAsync(sourcePath, CancellationToken.None)).Contains("Selected", StringComparison.Ordinal));
        Assert.IsTrue(XDocument.Load(workspace.GetPath("SampleLib", "SampleLib.csproj")).Descendants("ProjectReference")
            .Any(element => string.Equals(Path.GetFileName((string?)element.Attribute("Include")), "AnimalsShared.csproj", StringComparison.OrdinalIgnoreCase)));
    }

    [TestMethod]
    [DataRow("public enum Selected { A, B }", false)]
    [DataRow("public delegate int Selected(int x);", true)]
    public async Task Move_Type_To_Project_Preview_Moves_A_Sole_Global_Namespace_Enum_Or_Delegate(string declaration, bool isDelegate)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var consumer = isDelegate
            ? "public static class UsesSelected\n{\n    public static int Check() { Selected h = Twice; return h(2); }\n    private static int Twice(int x) => x * 2;\n}\n"
            : "public static class UsesSelected\n{\n    public static bool Check() { Selected s = Selected.A; return s == Selected.B; }\n}\n";
        var (sourcePath, consumerPath) = await PrepareMoveFixtureAsync(workspace, declaration + "\n", consumer);
        var targetPath = workspace.GetPath("AnimalsShared", "Source.cs");

        var preview = await CrossProjectRefactoringService.PreviewMoveTypeToProjectAsync(
            workspace.WorkspaceId, sourcePath, "Selected", "AnimalsShared", null, CancellationToken.None, preserveNamespace: true);

        var modified = PreviewStore.Retrieve(preview.PreviewToken)!.Value.ModifiedSolution;
        var target = modified.Projects.Single(p => p.Name == "AnimalsShared").Documents
            .Single(d => string.Equals(d.FilePath, targetPath, StringComparison.OrdinalIgnoreCase));
        var targetText = (await target.GetTextAsync(CancellationToken.None)).ToString();
        Assert.IsFalse(targetText.Contains("namespace", StringComparison.Ordinal), targetText);
        Assert.IsFalse(modified.Projects.SelectMany(p => p.Documents).Any(d =>
            string.Equals(d.FilePath, sourcePath, StringComparison.OrdinalIgnoreCase)));
        var errors = await CompileErrorsInAsync(modified, consumerPath, targetPath);
        Assert.AreEqual(0, errors.Count, $"The previewed solution must compile. Errors:\n{string.Join("\n", errors)}");
    }

    [TestMethod]
    public async Task Move_Type_To_Project_Preview_Moves_A_Generic_Delegate()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var (sourcePath, consumerPath) = await PrepareMoveFixtureAsync(
            workspace,
            "namespace Old;\n\npublic delegate T Selected<T>(T value);\n\npublic class Keep { }\n",
            "using Old;\nnamespace Consumers;\n\npublic static class UsesSelected\n{\n    public static int Check() { Selected<int> h = x => x; return h(2); }\n}\n");
        var targetPath = workspace.GetPath("AnimalsShared", "Source.cs");

        var preview = await CrossProjectRefactoringService.PreviewMoveTypeToProjectAsync(
            workspace.WorkspaceId, sourcePath, "Selected", "AnimalsShared", null, CancellationToken.None, preserveNamespace: true);

        var modified = PreviewStore.Retrieve(preview.PreviewToken)!.Value.ModifiedSolution;
        var errors = await CompileErrorsInAsync(modified, sourcePath, consumerPath, targetPath);
        Assert.AreEqual(0, errors.Count, $"The previewed solution must compile. Errors:\n{string.Join("\n", errors)}");
    }

    [TestMethod]
    [DataRow("public enum Selected { A, B }", "AnimalsShared")]
    [DataRow("public delegate int Selected(int x);", "AnimalsShared")]
    public async Task Move_Type_To_Project_Preview_Uses_The_Target_Project_Namespace_By_Default(string declaration, string expectedNamespace)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var (sourcePath, _) = await PrepareMoveFixtureAsync(workspace, $"namespace Old;\n\n{declaration}\n\npublic class Keep {{ }}\n", EnumConsumer);

        var preview = await CrossProjectRefactoringService.PreviewMoveTypeToProjectAsync(
            workspace.WorkspaceId, sourcePath, "Selected", "AnimalsShared", null, CancellationToken.None, preserveNamespace: false);

        var modified = PreviewStore.Retrieve(preview.PreviewToken)!.Value.ModifiedSolution;
        var compilation = await modified.Projects.Single(p => p.Name == "AnimalsShared").GetCompilationAsync(CancellationToken.None);
        Assert.IsNotNull(compilation!.GetTypeByMetadataName($"{expectedNamespace}.Selected"));
        Assert.IsNull(compilation.GetTypeByMetadataName("Old.Selected"));
    }

    /// <summary>The destination-collision guard must see an enum or delegate (it used to be skipped for them).</summary>
    [TestMethod]
    [DataRow("public class Selected { }", "public enum Selected { A, B }", DisplayName = "enum vs class")]
    [DataRow("public enum Selected { C }", "public enum Selected { A, B }", DisplayName = "enum vs enum")]
    [DataRow("public delegate void Selected();", "public delegate int Selected(int x);", DisplayName = "delegate vs delegate")]
    [DataRow("public enum Selected { C }", "public delegate int Selected(int x);", DisplayName = "delegate vs enum")]
    public async Task Move_Type_To_Project_Preview_Refuses_An_Enum_Or_Delegate_Colliding_At_The_Destination(string existing, string moved)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        AddProjectToCopiedSolution(workspace.RootPath, "AnimalsShared", "net10.0");
        await File.WriteAllTextAsync(workspace.GetPath("AnimalsShared", "Existing.cs"),
            $"namespace Old;\n\n{existing}\n", CancellationToken.None);
        var (sourcePath, _) = await PrepareMoveFixtureAsync(
            workspace, $"namespace Old;\n\n{moved}\n\npublic class Keep {{ }}\n", EnumConsumer, addTarget: false);

        var ex = await Assert.ThrowsExactlyAsync<PublicInvalidOperationException>(() =>
            CrossProjectRefactoringService.PreviewMoveTypeToProjectAsync(
                workspace.WorkspaceId, sourcePath, "Selected", "AnimalsShared", null, CancellationToken.None, preserveNamespace: true));

        StringAssert.StartsWith(ex.Message, "The destination already contains a type with the same namespace, name, and arity.");
    }

    [TestMethod]
    [DataRow("public enum Selected { A }")]
    [DataRow("public delegate void Selected();")]
    public async Task Move_Type_To_Project_Preview_Refuses_A_Nested_Enum_Or_Delegate(string declaration)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var (sourcePath, _) = await PrepareMoveFixtureAsync(
            workspace, $"namespace Old;\n\npublic class Outer\n{{\n    {declaration}\n}}\n", EnumConsumer);

        var ex = await Assert.ThrowsExactlyAsync<PublicInvalidOperationException>(() =>
            CrossProjectRefactoringService.PreviewMoveTypeToProjectAsync(
                workspace.WorkspaceId, sourcePath, "Selected", "AnimalsShared", null, CancellationToken.None, preserveNamespace: true));

        Assert.AreEqual("Moving a nested type would change its containing type. Select a top-level type.", ex.Message);
    }

    [TestMethod]
    [DataRow("public enum Selected { A }")]
    [DataRow("public delegate void Selected();")]
    public async Task Move_Type_To_Project_Preview_Refuses_An_Enum_Or_Delegate_When_The_Target_File_Exists(string declaration)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        AddProjectToCopiedSolution(workspace.RootPath, "AnimalsShared", "net10.0");
        await File.WriteAllTextAsync(workspace.GetPath("AnimalsShared", "Source.cs"), "namespace Other;\n\npublic class Taken { }\n", CancellationToken.None);
        var (sourcePath, _) = await PrepareMoveFixtureAsync(
            workspace, $"namespace Old;\n\n{declaration}\n\npublic class Keep {{ }}\n", EnumConsumer, addTarget: false);

        var ex = await Assert.ThrowsExactlyAsync<PublicInvalidOperationException>(() =>
            CrossProjectRefactoringService.PreviewMoveTypeToProjectAsync(
                workspace.WorkspaceId, sourcePath, "Selected", "AnimalsShared", null, CancellationToken.None, preserveNamespace: true));

        AssertPathFreeCollision(ex, "move_type_to_project_preview", workspace.RootPath, "Target file already exists", "Source.cs");
    }

    private static async Task<(string SourcePath, string ConsumerPath)> PrepareMoveFixtureAsync(
        IsolatedWorkspaceScope workspace, string source, string consumer, bool addTarget = true)
    {
        if (addTarget)
            AddProjectToCopiedSolution(workspace.RootPath, "AnimalsShared", "net10.0");
        var directory = Path.Combine(workspace.GetPath("SampleLib"), MoveKindFixtureDirectory);
        Directory.CreateDirectory(directory);
        var sourcePath = Path.Combine(directory, "Source.cs");
        var consumerPath = Path.Combine(directory, "Consumer.cs");
        await File.WriteAllTextAsync(sourcePath, source, CancellationToken.None);
        await File.WriteAllTextAsync(consumerPath, consumer, CancellationToken.None);
        await workspace.LoadAsync(CancellationToken.None);
        return (sourcePath, consumerPath);
    }

    private static async Task<IReadOnlyList<string>> CompileErrorsInAsync(
        Microsoft.CodeAnalysis.Solution solution, params string[] filePaths)
    {
        var errors = new List<string>();
        foreach (var project in solution.Projects.Where(p => p.Name is "SampleLib" or "AnimalsShared"))
        {
            var compilation = await project.GetCompilationAsync(CancellationToken.None);
            Assert.IsNotNull(compilation);
            foreach (var diagnostic in compilation.GetDiagnostics(CancellationToken.None))
            {
                if (diagnostic.Severity != Microsoft.CodeAnalysis.DiagnosticSeverity.Error) continue;
                var path = diagnostic.Location.SourceTree?.FilePath;
                if (path is not null && filePaths.Any(f => string.Equals(f, path, StringComparison.OrdinalIgnoreCase)))
                    errors.Add(diagnostic.ToString());
            }
        }
        return errors;
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Dependency_Inversion_Preview_And_Apply_Rewrites_Constructor_Parameters(bool useInterfaceFolder)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        AddProjectToCopiedSolution(workspace.RootPath, "Contracts", "net10.0");
        var consumerFilePath = workspace.GetPath("SampleApp", "AnimalCoordinator.cs");
        File.WriteAllText(
            consumerFilePath,
            "using SampleLib;\n\npublic class AnimalCoordinator\n{\n    public AnimalCoordinator(AnimalService service)\n    {\n    }\n}\n");

        var sourceFilePath = workspace.GetPath("SampleLib", "AnimalService.cs");
        var interfaceDirectory = useInterfaceFolder
            ? workspace.GetPath("Contracts", "Interfaces")
            : workspace.GetPath("Contracts");
        Directory.CreateDirectory(interfaceDirectory);
        var interfaceFilePath = Path.Combine(interfaceDirectory, "IAnimalService.cs");
        var interfaceNamespace = useInterfaceFolder ? "Contracts.Interfaces" : "Contracts";
        UseAcyclicAnimalServiceSignature(workspace);
        await workspace.LoadAsync(CancellationToken.None);

        var preview = await CrossProjectRefactoringService.PreviewDependencyInversionAsync(
            workspace.WorkspaceId,
            sourceFilePath,
            "AnimalService",
            "IAnimalService",
            "Contracts",
            CancellationToken.None);

        var modified = PreviewStore.Retrieve(preview.PreviewToken)!.Value.ModifiedSolution;
        var generatedInterface = modified.Projects.Single(project => project.Name == "Contracts").Documents
            .Single(document => document.Name == "IAnimalService.cs");
        Assert.AreEqual(interfaceFilePath, generatedInterface.FilePath);
        var generatedCompilation = await generatedInterface.Project.GetCompilationAsync(CancellationToken.None);
        Assert.IsNotNull(generatedCompilation!.GetTypeByMetadataName(interfaceNamespace + ".IAnimalService"));
        await TestInfrastructure.InterfaceExtractionTestContext.AssertCompilesAsync(modified);
        var applyResult = await RefactoringService.ApplyRefactoringAsync(preview.PreviewToken, "test_apply", CancellationToken.None);
        Assert.IsTrue(applyResult.Success, applyResult.Error);
        Assert.IsTrue(File.Exists(interfaceFilePath));

        var consumerContents = await File.ReadAllTextAsync(consumerFilePath, CancellationToken.None);
        Assert.IsTrue(consumerContents.Contains("IAnimalService", StringComparison.Ordinal));
        // Constructor parameter must now declare the interface, not the concrete class. Use a
        // word-boundary-aware check so `IAnimalService service` (the desired post-fix output)
        // doesn't trip a naive "AnimalService service" substring match.
        Assert.IsFalse(
            consumerContents.Contains("(AnimalService service", StringComparison.Ordinal),
            $"Constructor still declares concrete type.\nConsumer contents:\n{consumerContents}");
        StringAssert.Contains(consumerContents, "IAnimalService service");

        await WorkspaceManager.ReloadAsync(workspace.WorkspaceId, CancellationToken.None);
        var reloadedConsumer = WorkspaceManager.GetCurrentSolution(workspace.WorkspaceId)
            .Projects.Single(project => project.Name == "SampleApp");
        var reloadedCompilation = await reloadedConsumer.GetCompilationAsync(CancellationToken.None);
        var coordinator = reloadedCompilation!.GetTypeByMetadataName("AnimalCoordinator");
        var parameter = coordinator!.InstanceConstructors.Single().Parameters.Single();
        var reloadedInterface = reloadedCompilation.GetTypeByMetadataName(interfaceNamespace + ".IAnimalService");
        Assert.IsNotNull(reloadedInterface);
        Assert.AreEqual("Contracts", reloadedInterface.ContainingAssembly.Name);
        Assert.IsTrue(Microsoft.CodeAnalysis.SymbolEqualityComparer.Default.Equals(reloadedInterface, parameter.Type));
    }

    [TestMethod]
    public async Task Dependency_Inversion_Preview_Appends_Interface_WithTrailingCommaFormatting()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        AddProjectToCopiedSolution(workspace.RootPath, "Contracts", "net10.0");
        var sourceFilePath = workspace.GetPath("SampleLib", "JobQueue.cs");
        File.WriteAllText(
            sourceFilePath,
            """
            namespace SampleLib;

            public interface IJobQueue<T>
            {
                void Enqueue(T request);
            }

            public class JobQueue : IJobQueue<string>
            {
                public void Enqueue(string request)
                {
                }
            }
            """);

        await workspace.LoadAsync(CancellationToken.None);

        var preview = await CrossProjectRefactoringService.PreviewDependencyInversionAsync(
            workspace.WorkspaceId,
            sourceFilePath,
            "JobQueue",
            "IJobQueueInverted",
            "Contracts",
            CancellationToken.None);

        await TestInfrastructure.InterfaceExtractionTestContext.AssertCompilesAsync(PreviewStore.Retrieve(preview.PreviewToken)!.Value.ModifiedSolution);
        var applyResult = await RefactoringService.ApplyRefactoringAsync(preview.PreviewToken, "test_apply", CancellationToken.None);
        Assert.IsTrue(applyResult.Success, applyResult.Error);

        var sourceContents = await File.ReadAllTextAsync(sourceFilePath, CancellationToken.None);
        var normalized = sourceContents.Replace("\r\n", "\n", StringComparison.Ordinal);

        Assert.IsFalse(
            normalized.Contains("IJobQueue<string>\n, Contracts.IJobQueueInverted", StringComparison.Ordinal),
            $"Existing base-list append must not put the comma at the start of the new line.\nFile contents:\n{sourceContents}");
        StringAssert.Contains(
            normalized,
            "public class JobQueue : IJobQueue<string>,\n    Contracts.IJobQueueInverted",
            $"Interface list should use comma-trailing formatting.\nFile contents:\n{sourceContents}");
    }

    [TestMethod]
    public async Task Extract_Interface_Preview_Generates_Formatted_Interface_File_Across_Projects()
    {
        // Regression for dr-9-2-format-bug-001-cross-project-interface-extractio.
        // Before the fix: the generated interface file read
        //     `publicinterfaceIAnimalService{...}`
        // with every token glued together, and the source class's base list emitted
        //     `public class AnimalService\n : IAnimalService{`
        // with `{` glued to the interface name. After the fix both shapes are readable C#.
        await using var workspace = CreateIsolatedWorkspaceCopy();
        AddProjectToCopiedSolution(workspace.RootPath, "Contracts", "net10.0");
        var sourceFilePath = workspace.GetPath("SampleLib", "AnimalService.cs");
        var interfaceFilePath = workspace.GetPath("Contracts", "IAnimalService.cs");
        UseAcyclicAnimalServiceSignature(workspace);
        await workspace.LoadAsync(CancellationToken.None);

        var preview = await CrossProjectRefactoringService.PreviewExtractInterfaceAsync(
            workspace.WorkspaceId,
            sourceFilePath,
            "AnimalService",
            "IAnimalService",
            "Contracts",
            CancellationToken.None);

        var applyResult = await RefactoringService.ApplyRefactoringAsync(preview.PreviewToken, "test_apply", CancellationToken.None);
        Assert.IsTrue(applyResult.Success, applyResult.Error);

        var interfaceText = await File.ReadAllTextAsync(interfaceFilePath, CancellationToken.None);

        // --- Interface file whitespace assertions ---
        // (1) Keywords and identifiers must be separated by whitespace.
        Assert.IsFalse(
            interfaceText.Contains("publicinterface", StringComparison.Ordinal),
            $"Interface file has glued-together tokens (FORMAT-BUG-001 regression).\nFile contents:\n{interfaceText}");
        Assert.IsFalse(
            interfaceText.Contains("interfaceIAnimalService", StringComparison.Ordinal),
            $"Interface file has glued-together tokens (FORMAT-BUG-001 regression).\nFile contents:\n{interfaceText}");
        StringAssert.Contains(interfaceText, "public interface IAnimalService");

        // (2) Opening brace must be on a line following the declaration (either same-line with a
        //     preceding space or on its own line).
        Assert.IsFalse(
            interfaceText.Contains("IAnimalService{", StringComparison.Ordinal),
            $"Interface file has opening brace glued to declaration identifier (FORMAT-BUG-001 regression).\nFile contents:\n{interfaceText}");

        // (3) File must span multiple lines (reformatted output, not a one-liner).
        var lineCount = interfaceText.Split('\n').Length;
        Assert.IsTrue(
            lineCount >= 4,
            $"Interface file was emitted on {lineCount} line(s); expected at least 4 for a formatted file.\nFile contents:\n{interfaceText}");

        // (4) Parameter lists and method signatures must have whitespace preserved.
        Assert.IsFalse(
            interfaceText.Contains("IEnumerable<string>animals", StringComparison.Ordinal),
            $"Interface file has glued-together parameter type and name (FORMAT-BUG-001 regression).\nFile contents:\n{interfaceText}");

        // --- Source file base-list assertions ---
        var sourceContents = await File.ReadAllTextAsync(sourceFilePath, CancellationToken.None);
        Assert.IsTrue(
            sourceContents.Contains("IAnimalService", StringComparison.Ordinal),
            "Source class should declare the new interface in its base list.");
        // The `{` of the class body must not be glued onto the interface name.
        Assert.IsFalse(
            sourceContents.Contains("IAnimalService{", StringComparison.Ordinal),
            $"Source class has `{{` glued onto the interface base type (FORMAT-BUG-001 regression).\nFile contents:\n{sourceContents}");
    }

    [TestMethod]
    public async Task Dependency_Inversion_Preview_Preserves_Source_File_Formatting()
    {
        // Regression for dr-9-3-format-bug-002-destroys-source-formatting (FORMAT-BUG-002).
        // Before the fix: CreateInterfaceExtractionSolutionAsync called
        //     updatedSourceRoot = ((CompilationUnitSyntax)updatedSourceRoot).NormalizeWhitespace();
        // which re-flowed the ENTIRE source compilation unit — collapsed intentional spacing,
        // dropped blank lines, reshuffled indentation. After the fix the source file's original
        // trivia is preserved; only the targeted `: IName` edit is applied.
        //
        // Seed the source file with distinctive whitespace (multiple spaces inside a parameter
        // list, blank lines between members, trailing whitespace) so NormalizeWhitespace would
        // be instantly observable as a regression.
        await using var workspace = CreateIsolatedWorkspaceCopy();
        AddProjectToCopiedSolution(workspace.RootPath, "Contracts", "net10.0");
        var sourceFilePath = workspace.GetPath("SampleLib", "AnimalService.cs");
        var consumerFilePath = workspace.GetPath("SampleApp", "AnimalCoordinator.cs");
        File.WriteAllText(
            consumerFilePath,
            "using SampleLib;\n\npublic class AnimalCoordinator\n{\n    public AnimalCoordinator(AnimalService service)\n    {\n    }\n}\n");

        AddGeometrySignatureOwner(workspace);
        const string distinctiveSource = """
            using Geometry;

            namespace SampleLib;

            public class AnimalService
            {


                public    void    MakeThemSpeak(   IEnumerable<Shape>     animals   )
                {
                    foreach (var animal in animals)
                    {
                        var sound = animal.Speak();
                        Console.WriteLine($"{animal.Name} says {sound}");
                    }
                }

                public int CountAnimals(List<Shape> animals)
                {
                    return animals.Count;
                }
            }

            """;
        File.WriteAllText(sourceFilePath, distinctiveSource);

        await workspace.LoadAsync(CancellationToken.None);

        var preview = await CrossProjectRefactoringService.PreviewDependencyInversionAsync(
            workspace.WorkspaceId,
            sourceFilePath,
            "AnimalService",
            "IAnimalService",
            "Contracts",
            CancellationToken.None);

        await TestInfrastructure.InterfaceExtractionTestContext.AssertCompilesAsync(PreviewStore.Retrieve(preview.PreviewToken)!.Value.ModifiedSolution);
        var applyResult = await RefactoringService.ApplyRefactoringAsync(preview.PreviewToken, "test_apply", CancellationToken.None);
        Assert.IsTrue(applyResult.Success, applyResult.Error);

        var sourceContents = await File.ReadAllTextAsync(sourceFilePath, CancellationToken.None);

        // (1) Distinctive parameter-list spacing survives the preview+apply round-trip.
        StringAssert.Contains(
            sourceContents,
            "MakeThemSpeak(   IEnumerable<Shape>     animals   )",
            $"Source parameter-list whitespace was collapsed (FORMAT-BUG-002 regression).\nFile contents:\n{sourceContents}");

        // (2) Distinctive spacing inside the signature (between modifier, return type, and name)
        //     survives. NormalizeWhitespace would rewrite `public    void    MakeThemSpeak` as
        //     `public void MakeThemSpeak`.
        StringAssert.Contains(
            sourceContents,
            "public    void    MakeThemSpeak",
            $"Source signature whitespace was collapsed (FORMAT-BUG-002 regression).\nFile contents:\n{sourceContents}");

        // (3) Multi-line blank-line separation between members survives. The original source was
        //     written with `\n` line endings; the AddBaseType edit may introduce a `\r\n` where
        //     the class body's `{` was relocated, but the two consecutive blank lines between `{`
        //     and the first member must survive intact. Normalize to `\n` before asserting.
        var normalized = sourceContents.Replace("\r\n", "\n", StringComparison.Ordinal);
        StringAssert.Contains(
            normalized,
            "\n{\n\n\n    public",
            $"Source blank-line structure was collapsed (FORMAT-BUG-002 regression).\nFile contents:\n{sourceContents}");

        // (4) The targeted `: IAnimalService` edit was applied with correct spacing.
        StringAssert.Contains(sourceContents, "class AnimalService : Contracts.IAnimalService");
        Assert.IsFalse(
            sourceContents.Contains("IAnimalService{", StringComparison.Ordinal),
            $"Source class has `{{` glued onto the interface base type (regression).\nFile contents:\n{sourceContents}");

        // (5) Consumer parameter-type replacement preserved the space between type and name.
        var consumerContents = await File.ReadAllTextAsync(consumerFilePath, CancellationToken.None);
        StringAssert.Contains(
            consumerContents,
            "IAnimalService service",
            $"Consumer parameter lost whitespace between type and name (FORMAT-BUG-002 regression).\nFile contents:\n{consumerContents}");
        Assert.IsFalse(
            consumerContents.Contains("IAnimalServiceservice", StringComparison.Ordinal),
            $"Consumer parameter has glued-together type and name (FORMAT-BUG-002 regression).\nFile contents:\n{consumerContents}");

        // (6) gh #765 — the DI-inversion path routes through CreateInterfaceExtractionSolutionAsync
        // which calls CreateInterfaceCompilationUnit just like PreviewExtractInterfaceAsync. The
        // generated interface in Contracts references Shape (lives in Geometry) via the
        // MakeThemSpeak / CountAnimals signatures; the using MUST be emitted or the apply round-trip
        // produces a CS0246 in the Contracts project. Guards against silent regression of the
        // semantic-walker pair on this path.
        var interfaceFilePath = workspace.GetPath("Contracts", "IAnimalService.cs");
        Assert.IsTrue(File.Exists(interfaceFilePath), "DI-inversion path must emit interface file.");
        var interfaceContents = await File.ReadAllTextAsync(interfaceFilePath, CancellationToken.None);
        StringAssert.Contains(
            interfaceContents,
            "using Geometry;",
            $"DI-inversion interface MUST emit `using Geometry;` — Shape is referenced by " +
            $"the synthesized interface signatures and lives in the independent project's namespace (gh #765).\nFile contents:\n{interfaceContents}");
    }

    [TestMethod]
    public async Task Extract_Interface_Cross_Project_Emits_Using_For_Independent_Project_Types()
    {
        // Regression for gh #765 (extract-interface-cross-project-uncompilable). Before the fix:
        // CrossProjectRefactoringService.CreateInterfaceCompilationUnit routed usings through
        // FilterUsingsForMember — a text-grep over the synthesized interface body that compared
        // each source-file using's last namespace segment against MinimallyQualifiedFormat short
        // names emitted into the interface text. The original regression used `Shape` from
        // `SampleLib.Hierarchy`; the using's last segment (`Hierarchy`) did not match the
        // short type name (`Shape`), so the using was dropped. The cross-project fallback at the
        // end of FilterUsingsForMember refused the full-source fallback, leaving an EMPTY
        // using list — producing a generated interface file whose method signature referenced
        // `Shape` without its namespace using, yielding CS0246 at compile time.
        //
        // After the fix: CollectReferencedNamespaces walks the type's public-instance member
        // symbols and collects every referenced type's containing namespace. The generated
        // interface emits a `using` for every collected namespace (excluding the interface's
        // own target namespace, which would be self-referential).
        await using var workspace = CreateIsolatedWorkspaceCopy();
        AddProjectToCopiedSolution(workspace.RootPath, "Contracts", "net10.0");

        // Replace SampleLib/AnimalService.cs with a fixture whose method signature pulls in a
        // type from an independent project. The interface file must emit `using Geometry;`
        // or the apply round-trip produces uncompilable code.
        AddGeometrySignatureOwner(workspace);
        var sourceFilePath = workspace.GetPath("SampleLib", "AnimalService.cs");
        const string sourceWithIndependentNamespaceDependency = """
            using Geometry;

            namespace SampleLib;

            public class AnimalService
            {
                public Shape GetShape()
                {
                    throw new System.NotImplementedException();
                }

                public List<Shape> GetShapes()
                {
                    return new List<Shape>();
                }
            }
            """;
        File.WriteAllText(sourceFilePath, sourceWithIndependentNamespaceDependency);

        var interfaceFilePath = workspace.GetPath("Contracts", "IAnimalService.cs");
        await workspace.LoadAsync(CancellationToken.None);

        var preview = await CrossProjectRefactoringService.PreviewExtractInterfaceAsync(
            workspace.WorkspaceId,
            sourceFilePath,
            "AnimalService",
            "IAnimalService",
            "Contracts",
            CancellationToken.None);

        await TestInfrastructure.InterfaceExtractionTestContext.AssertCompilesAsync(PreviewStore.Retrieve(preview.PreviewToken)!.Value.ModifiedSolution);
        var applyResult = await RefactoringService.ApplyRefactoringAsync(preview.PreviewToken, "test_apply", CancellationToken.None);
        Assert.IsTrue(applyResult.Success, applyResult.Error);
        Assert.IsTrue(File.Exists(interfaceFilePath));

        var interfaceText = await File.ReadAllTextAsync(interfaceFilePath, CancellationToken.None);

        // (1) The required using for the independent project namespace MUST be emitted.
        // Without this the generated interface references `Shape` with no `using`, producing
        // CS0246 in the consumer project at compile time.
        StringAssert.Contains(
            interfaceText,
            "using Geometry;",
            $"Generated interface MUST emit `using Geometry;` — the source type's " +
            $"method signature references Shape from that namespace (gh #765).\nFile contents:\n{interfaceText}");

        // (2) The synthesized interface signature itself must reference the short name
        // `Shape` (MinimallyQualifiedFormat) — proving the using actually disambiguates it.
        StringAssert.Contains(interfaceText, "Shape GetShape");

        // (3) The generated file must parse as valid C# (sanity that the structural shape is intact).
        var tree = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(interfaceText);
        var parseDiagnostics = tree.GetDiagnostics()
            .Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error)
            .ToList();
        Assert.AreEqual(
            0,
            parseDiagnostics.Count,
            $"Generated interface must parse as valid C#. Diagnostics: {string.Join("; ", parseDiagnostics.Select(d => d.ToString()))}\nFile contents:\n{interfaceText}");

        // (4) The interface's target namespace must NOT also appear as a self-referential using
        // (e.g. if the target namespace happens to match a referenced symbol's namespace by
        // coincidence, the walker is supposed to exclude it). The target namespace here is
        // derived from the Contracts project root, so it should be just "Contracts" — and there
        // should not be a `using Contracts;` line because no symbol lives in that namespace yet.
        Assert.IsFalse(
            interfaceText.Contains("using Contracts;", StringComparison.Ordinal),
            $"Generated interface must not emit a using for its own target namespace.\nFile contents:\n{interfaceText}");
    }

    [TestMethod]
    public async Task Extract_Interface_Cross_Project_Recurses_Into_Generic_Arguments_For_Independent_Project_Types()
    {
        // Companion to Extract_Interface_Cross_Project_Emits_Using_For_Independent_Project_Types.
        // Covers the recursive case: `Task<Geometry.Shape>` must contribute both
        // `System.Threading.Tasks` AND the independent project's namespace (the inner generic
        // argument). Mirrors `ExtractInterface_Recurses_Into_Generic_Arguments` in the
        // same-project semantic-using tests.
        await using var workspace = CreateIsolatedWorkspaceCopy();
        AddProjectToCopiedSolution(workspace.RootPath, "Contracts", "net10.0");
        AddGeometrySignatureOwner(workspace);

        var sourceFilePath = workspace.GetPath("SampleLib", "AnimalService.cs");
        const string sourceWithGenericArg = """
            using System.Threading.Tasks;
            using Geometry;

            namespace SampleLib;

            public class AnimalService
            {
                public Task<Shape> FetchAsync()
                {
                    throw new System.NotImplementedException();
                }
            }
            """;
        File.WriteAllText(sourceFilePath, sourceWithGenericArg);

        var interfaceFilePath = workspace.GetPath("Contracts", "IAnimalService.cs");
        await workspace.LoadAsync(CancellationToken.None);

        var preview = await CrossProjectRefactoringService.PreviewExtractInterfaceAsync(
            workspace.WorkspaceId,
            sourceFilePath,
            "AnimalService",
            "IAnimalService",
            "Contracts",
            CancellationToken.None);

        await TestInfrastructure.InterfaceExtractionTestContext.AssertCompilesAsync(PreviewStore.Retrieve(preview.PreviewToken)!.Value.ModifiedSolution);
        var applyResult = await RefactoringService.ApplyRefactoringAsync(preview.PreviewToken, "test_apply", CancellationToken.None);
        Assert.IsTrue(applyResult.Success, applyResult.Error);

        var interfaceText = await File.ReadAllTextAsync(interfaceFilePath, CancellationToken.None);
        Assert.IsFalse(interfaceText.Contains("using System.Threading.Tasks;", StringComparison.Ordinal),
            $"Destination project implicit global using already supplies Task.\nFile contents:\n{interfaceText}");
        StringAssert.Contains(
            interfaceText,
            "using Geometry;",
            $"Generated interface MUST emit `using Geometry;` — the inner generic " +
            $"argument Shape lives there. Recursion through TypeArguments is the gh #765 fix.\nFile contents:\n{interfaceText}");
    }

    [TestMethod]
    public async Task Move_Type_To_Project_Preview_Rejects_Circular_Dependency_With_Human_Readable_Names()
    {
        // Regression for move-type-to-project-preview-leaks-projectid-tokens.
        // Before the fix: EnsureProjectReference called solution.AddProjectReference with no
        // cycle pre-check, causing Roslyn internals to throw an InvalidOperationException whose
        // message contained raw "(ProjectId, #<guid> - <abs-path>)" tuple strings.
        // After the fix: the error message uses human-readable project names.
        await using var workspace = CreateIsolatedWorkspaceCopy();

        // Set up CircularTarget with a pre-existing reference back to SampleLib.
        // CircularTarget -> SampleLib already exists, so adding SampleLib -> CircularTarget
        // would create a cycle.
        AddProjectToCopiedSolution(workspace.RootPath, "CircularTarget", "net10.0");
        var circularTargetCsproj = workspace.GetPath("CircularTarget", "CircularTarget.csproj");
        var sampleLibRelativePath = Path.Combine("..", "SampleLib", "SampleLib.csproj");
        File.WriteAllText(
            circularTargetCsproj,
            $"<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n    <TargetFramework>net10.0</TargetFramework>\n    <Nullable>enable</Nullable>\n    <ImplicitUsings>enable</ImplicitUsings>\n  </PropertyGroup>\n  <ItemGroup>\n    <ProjectReference Include=\"{sampleLibRelativePath}\" />\n  </ItemGroup>\n</Project>\n");

        var sourceFilePath = workspace.GetPath("SampleLib", "Dog.cs");
        await workspace.LoadAsync(CancellationToken.None);

        var exception = await Assert.ThrowsExactlyAsync<PublicInvalidOperationException>(async () =>
            await CrossProjectRefactoringService.PreviewMoveTypeToProjectAsync(
                workspace.WorkspaceId,
                sourceFilePath,
                "Dog",
                "CircularTarget",
                null,
                CancellationToken.None,
                preserveNamespace: false));

        // Message must contain the human-readable project names.
        StringAssert.Contains(exception.Message, "SampleLib");
        StringAssert.Contains(exception.Message, "CircularTarget");

        // Message must NOT contain raw ProjectId tuple tokens leaked from Roslyn internals.
        Assert.IsFalse(
            exception.Message.Contains("ProjectId", StringComparison.Ordinal),
            $"Error message leaks raw ProjectId token (regression).\nActual message: {exception.Message}");

        // The refusal must survive the tool error envelope verbatim instead of the generic fallback.
        var envelopeMessage = GetEnvelopeMessage(exception);
        Assert.AreEqual(exception.Message, envelopeMessage);
        StringAssert.Contains(envelopeMessage, "SampleLib");
        StringAssert.Contains(envelopeMessage, "CircularTarget");
    }

    [TestMethod]
    public async Task Move_Type_To_Project_Preview_Existing_Target_File_Refusal_Omits_Path_Through_Envelope()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        AddProjectToCopiedSolution(workspace.RootPath, "Contracts", "net10.0");
        var sourceFilePath = workspace.GetPath("SampleLib", "Dog.cs");
        File.WriteAllText(workspace.GetPath("Contracts", "Dog.cs"), "// pre-existing placeholder\n");
        await workspace.LoadAsync(CancellationToken.None);

        var exception = await Assert.ThrowsExactlyAsync<PublicInvalidOperationException>(async () =>
            await CrossProjectRefactoringService.PreviewMoveTypeToProjectAsync(
                workspace.WorkspaceId,
                sourceFilePath,
                "Dog",
                "Contracts",
                null,
                CancellationToken.None,
                preserveNamespace: false));

        AssertPathFreeCollision(exception, "move_type_to_project_preview", workspace.RootPath, "Target file already exists", "Dog.cs");
    }

    [TestMethod]
    public async Task Extract_Interface_Preview_Existing_Interface_File_Refusal_Omits_Path_Through_Envelope()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        AddProjectToCopiedSolution(workspace.RootPath, "Contracts", "net10.0");
        var sourceFilePath = workspace.GetPath("SampleLib", "AnimalService.cs");
        var interfacesDirectory = workspace.GetPath("Contracts", "Interfaces");
        Directory.CreateDirectory(interfacesDirectory);
        File.WriteAllText(Path.Combine(interfacesDirectory, "IAnimalService.cs"), "// pre-existing placeholder\n");
        await workspace.LoadAsync(CancellationToken.None);

        var exception = await Assert.ThrowsExactlyAsync<PublicInvalidOperationException>(async () =>
            await CrossProjectRefactoringService.PreviewExtractInterfaceAsync(
                workspace.WorkspaceId,
                sourceFilePath,
                "AnimalService",
                "IAnimalService",
                "Contracts",
                CancellationToken.None));

        AssertPathFreeCollision(exception, "extract_interface_cross_project_preview", workspace.RootPath, "Target interface file already exists", "IAnimalService.cs");
    }

    private static string GetEnvelopeMessage(Exception exception)
    {
        using var envelope = JsonDocument.Parse(ToolErrorHandler.ClassifyAndFormat(exception, "move_type_to_project_preview"));
        return envelope.RootElement.GetProperty("message").GetString()!;
    }

    private static void AssertPathFreeCollision(
        Exception exception, string tool, string workspaceRoot, string reason, string fileName)
    {
        Assert.IsNull(exception.InnerException);
        var raw = ToolErrorHandler.ClassifyAndFormat(exception, tool);
        using var envelope = JsonDocument.Parse(raw);
        var payload = envelope.RootElement;
        Assert.IsTrue(payload.GetProperty("error").GetBoolean(), raw);
        Assert.AreEqual(tool, payload.GetProperty("tool").GetString(), raw);
        Assert.AreEqual("InvalidOperation", payload.GetProperty("category").GetString(), raw);
        Assert.AreEqual("InvalidOperationException", payload.GetProperty("exceptionType").GetString(), raw);
        var message = payload.GetProperty("message").GetString()!;
        Assert.AreEqual(exception.Message, message);
        StringAssert.Contains(message, reason);
        Assert.IsFalse(message.Contains(workspaceRoot, StringComparison.OrdinalIgnoreCase), raw);
        Assert.IsFalse(message.Contains(fileName, StringComparison.OrdinalIgnoreCase), raw);
        StringAssert.Contains(message, "destination");
    }

    /// <summary>
    /// Perf-refactor regression (refactor-services-full-solution-scan-perf): dependency-inversion's
    /// post-extraction constructor rewrite now uses <c>SymbolFinder.FindReferencesAsync</c> instead
    /// of a brute-force scan over every document in the solution. This must still rewrite a
    /// constructor parameter in a project that references the extracted type only TRANSITIVELY
    /// (Downstream → MidLib → SampleLib), which the old full-solution walk covered by inspecting
    /// every project unconditionally.
    /// </summary>
    [TestMethod]
    public async Task Dependency_Inversion_Rewrites_Constructor_Parameter_In_Transitively_Referencing_Project()
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        AddProjectToCopiedSolution(workspace.RootPath, "Contracts", "net10.0");
        // MidLib references SampleLib directly; Downstream references MidLib only — so Downstream's
        // reference to SampleLib (and AnimalService) is purely transitive.
        AddProjectWithReferenceToCopiedSolution(workspace.RootPath, "MidLib", "net10.0", "SampleLib/SampleLib.csproj");
        AddProjectWithReferenceToCopiedSolution(workspace.RootPath, "Downstream", "net10.0", "MidLib/MidLib.csproj");

        var downstreamDirectory = Path.Combine(workspace.RootPath, "Downstream");
        var consumerFilePath = Path.Combine(downstreamDirectory, "DownstreamCoordinator.cs");
        File.WriteAllText(
            consumerFilePath,
            "using SampleLib;\n\nnamespace Downstream;\n\npublic class DownstreamCoordinator\n{\n    public DownstreamCoordinator(AnimalService service)\n    {\n    }\n}\n");

        var sourceFilePath = workspace.GetPath("SampleLib", "AnimalService.cs");
        var interfaceFilePath = workspace.GetPath("Contracts", "IAnimalService.cs");
        // Restore so MSBuild's transitive project-reference flow makes SampleLib (and
        // AnimalService) visible to Downstream through MidLib — without it the transitive hop is
        // inactive and AnimalService would not resolve in Downstream at all.
        UseAcyclicAnimalServiceSignature(workspace);
        await RestoreWorkspaceAsync(workspace, CancellationToken.None);
        await workspace.LoadAsync(CancellationToken.None);

        var preview = await CrossProjectRefactoringService.PreviewDependencyInversionAsync(
            workspace.WorkspaceId,
            sourceFilePath,
            "AnimalService",
            "IAnimalService",
            "Contracts",
            CancellationToken.None);

        await TestInfrastructure.InterfaceExtractionTestContext.AssertCompilesAsync(PreviewStore.Retrieve(preview.PreviewToken)!.Value.ModifiedSolution);
        var applyResult = await RefactoringService.ApplyRefactoringAsync(preview.PreviewToken, "test_apply", CancellationToken.None);
        Assert.IsTrue(applyResult.Success, applyResult.Error);
        Assert.IsTrue(File.Exists(interfaceFilePath));

        var consumerContents = await File.ReadAllTextAsync(consumerFilePath, CancellationToken.None);
        Assert.IsFalse(
            consumerContents.Contains("(AnimalService service", StringComparison.Ordinal),
            $"Transitively-referencing consumer still declares the concrete type — FindReferencesAsync missed it.\nConsumer contents:\n{consumerContents}");
        StringAssert.Contains(consumerContents, "IAnimalService service");
    }

    private static void AddGeometrySignatureOwner(IsolatedWorkspaceScope workspace)
    {
        File.WriteAllText(workspace.GetPath("SampleApp", "Program.cs"),
            "var service = new SampleLib.AnimalService();\n");
        File.WriteAllText(workspace.GetPath("SampleLib.Tests", "AnimalServiceTests.cs"), """
            using Microsoft.VisualStudio.TestTools.UnitTesting;
            using SampleLib;

            namespace SampleLib.Tests;

            [TestClass]
            public class AnimalServiceTests
            {
                [TestMethod]
                public void CanConstructAnimalService() => Assert.IsNotNull(new AnimalService());
            }
            """);
        UseIndependentAnimalFormatterTests(workspace);
        AddProjectToCopiedSolution(workspace.RootPath, "Geometry", "net10.0");
        File.WriteAllText(workspace.GetPath("Geometry", "Shape.cs"), """
            namespace Geometry;
            public class Shape
            {
                public string Name => "shape";
                public string Speak() => Name;
            }
            """);
        var sourceProjectPath = workspace.GetPath("SampleLib", "SampleLib.csproj");
        var sourceProjectXml = XDocument.Load(sourceProjectPath);
        sourceProjectXml.Root!.Add(new XElement("ItemGroup", new XElement("ProjectReference",
            new XAttribute("Include", "../Geometry/Geometry.csproj"))));
        sourceProjectXml.Save(sourceProjectPath);
    }

    private static void AddProjectWithReferenceToCopiedSolution(
        string copiedRoot,
        string projectName,
        string targetFramework,
        string referencedProjectRelativePath)
    {
        var projectDirectory = Path.Combine(copiedRoot, projectName);
        Directory.CreateDirectory(projectDirectory);

        var includePath = ".." + Path.DirectorySeparatorChar + referencedProjectRelativePath.Replace('/', Path.DirectorySeparatorChar);
        var projectFilePath = Path.Combine(projectDirectory, projectName + ".csproj");
        File.WriteAllText(
            projectFilePath,
            $"<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n    <TargetFramework>{targetFramework}</TargetFramework>\n    <Nullable>enable</Nullable>\n    <ImplicitUsings>enable</ImplicitUsings>\n  </PropertyGroup>\n  <ItemGroup>\n    <ProjectReference Include=\"{includePath}\" />\n  </ItemGroup>\n</Project>\n");

        var solutionFilePath = Path.Combine(copiedRoot, "SampleSolution.slnx");
        var solutionDocument = XDocument.Load(solutionFilePath, LoadOptions.PreserveWhitespace);
        solutionDocument.Root?.Add(new XElement("Project", new XAttribute("Path", $"{projectName}/{projectName}.csproj")));
        solutionDocument.Save(solutionFilePath, SaveOptions.DisableFormatting);
    }


    private const string RefServiceSource = """
        namespace Contracts;

        public class RefService
        {
            private int _f;

            public ref int RefMethod() => ref _f;
            public ref readonly int RefReadonlyMethod() => ref _f;
            public ref int RefProperty => ref _f;
            public ref readonly int this[int index] => ref _f;
            public int Value() => _f;
        }
        """;

    private const string RefConsumerSource = """
        namespace Contracts;

        public class RefConsumer
        {
            public RefConsumer(RefService service)
            {
                ref int viaMethod = ref service.RefMethod();
                ref readonly int viaReadonly = ref service.RefReadonlyMethod();
                ref int viaProperty = ref service.RefProperty;
                ref readonly int viaIndexer = ref service[0];
                viaMethod = viaProperty + viaReadonly + viaIndexer + service.Value();
            }
        }

        public class RefRegistry
        {
            public void AddScoped<T>() { }
            public void AddScoped<TService, TImplementation>() { }
            public void Wire() { AddScoped<RefService>(); }
        }
        """;

    /// <summary>
    /// Compiles ref calls written against <c>IRefService</c> (which only exists after the extraction) in the consumer
    /// project: the projected interface must support the same ref-returning calls the class does.
    /// </summary>
    private static async Task AssertRefCallThroughInterfaceCompilesAsync(Microsoft.CodeAnalysis.Solution solution)
    {
        var withCall = solution.Projects.Single(p => p.Name == "Consumer").AddDocument("RefThroughInterface.cs", """
            namespace Contracts;

            public static class RefThroughInterface
            {
                public static int Call(IRefService service)
                {
                    ref int viaMethod = ref service.RefMethod();
                    ref readonly int viaReadonly = ref service.RefReadonlyMethod();
                    ref int viaProperty = ref service.RefProperty;
                    ref readonly int viaIndexer = ref service[0];
                    viaMethod = viaProperty + viaReadonly + viaIndexer + service.Value();
                    return viaMethod;
                }
            }
            """).Project.Solution;
        await TestInfrastructure.InterfaceExtractionTestContext.AssertCompilesAsync(withCall);
    }

    /// <summary>Dependency inversion retargets the consumer's constructor; extract-and-wire rewrites the DI registration text.</summary>
    private static async Task AssertConsumerWiredAsync(Microsoft.CodeAnalysis.Solution solution, string route)
    {
        var consumerText = (await solution.Projects.Single(p => p.Name == "Consumer").Documents.Single(d => d.Name == "RefConsumer.cs").GetTextAsync()).ToString();
        if (route == "dependency-inversion")
        {
            StringAssert.Contains(consumerText, "IRefService service");
            StringAssert.Contains(consumerText, "ref int viaMethod = ref service.RefMethod()");
        }
        else if (route == "extract-and-wire")
        {
            StringAssert.Contains(consumerText, "AddScoped<global::Contracts.IRefService, RefService>()");
            StringAssert.Contains(consumerText, "public RefConsumer(RefService service)");
        }
    }

    private static Task<string> PrepareRefFixtureAsync(IsolatedWorkspaceScope workspace) =>
        PrepareInterfaceRouteFixtureAsync(workspace, "RefService.cs", RefServiceSource, "RefConsumer.cs", RefConsumerSource);

    private static Task<RoslynMcp.Core.Models.RefactoringPreviewDto> PreviewRefRouteAsync(
        string route, string workspaceId, string sourcePath, RoslynMcp.Roslyn.Services.CompositePreviewStore stores) =>
        PreviewInterfaceRouteAsync(route, workspaceId, sourcePath, "RefService", stores);

    private static async Task AssertRefContractAsync(Microsoft.CodeAnalysis.Solution solution, string receiverProject)
    {
        var contract = (await solution.Projects.Single(p => p.Name == receiverProject).GetCompilationAsync())!
            .GetTypeByMetadataName("Contracts.IRefService")!;
        Assert.IsNotNull(contract);
        Microsoft.CodeAnalysis.IMethodSymbol Method(string name) => contract.GetMembers(name).OfType<Microsoft.CodeAnalysis.IMethodSymbol>().Single();
        Assert.AreEqual(Microsoft.CodeAnalysis.RefKind.Ref, Method("RefMethod").RefKind);
        Assert.AreEqual(Microsoft.CodeAnalysis.RefKind.RefReadOnly, Method("RefReadonlyMethod").RefKind);
        Assert.AreEqual(Microsoft.CodeAnalysis.RefKind.Ref, contract.GetMembers("RefProperty").OfType<Microsoft.CodeAnalysis.IPropertySymbol>().Single().RefKind);
        Assert.AreEqual(Microsoft.CodeAnalysis.RefKind.RefReadOnly, contract.GetMembers().OfType<Microsoft.CodeAnalysis.IPropertySymbol>().Single(p => p.IsIndexer).RefKind);
        Assert.AreEqual(Microsoft.CodeAnalysis.RefKind.None, Method("Value").RefKind);
    }

    [TestMethod]
    [DataRow("dependency-inversion")]
    [DataRow("extract-and-wire")]
    public async Task Ref_Returning_Members_Keep_Ref_Contract_With_Real_Ref_Call_Site_On_Route(string route)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var sourcePath = await PrepareRefFixtureAsync(workspace);
        var before = WorkspaceManager.GetCurrentSolution(workspace.WorkspaceId);
        var stores = new RoslynMcp.Roslyn.Services.CompositePreviewStore();

        var preview = await PreviewRefRouteAsync(route, workspace.WorkspaceId, sourcePath, stores);

        // Ref kinds on the emitted interface prove the route reached InterfaceMemberProjector: no other emitter exists.
        var pending = route == "extract-and-wire"
            ? TestInfrastructure.InterfaceExtractionTestContext.SerializedCompositePreview(before, stores.Retrieve(preview.PreviewToken, null)!.Value.Mutations)
            : PreviewStore.Retrieve(preview.PreviewToken)!.Value.ModifiedSolution;
        pending = await TestInfrastructure.InterfaceExtractionTestContext.ReparseSerializedDocumentsAsync(pending);
        await AssertRefContractAsync(pending, "Contracts");
        await TestInfrastructure.InterfaceExtractionTestContext.AssertCompilesAsync(pending);
        await AssertConsumerWiredAsync(pending, route);
        await AssertRefCallThroughInterfaceCompilesAsync(pending);
    }

    [TestMethod]
    [DataRow("standalone")]
    [DataRow("cross-project")]
    [DataRow("dependency-inversion")]
    [DataRow("extract-and-wire")]
    public async Task Ref_Returning_Interface_Apply_And_Reload_Preserves_Ref_Contract(string route)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        var sourcePath = await PrepareRefFixtureAsync(workspace);
        var stores = new RoslynMcp.Roslyn.Services.CompositePreviewStore();
        var preview = await PreviewRefRouteAsync(route, workspace.WorkspaceId, sourcePath, stores);

        var applied = route == "extract-and-wire"
            ? await new RoslynMcp.Roslyn.Services.CompositeApplyOrchestrator(WorkspaceManager, stores, undoService: UndoService).ApplyCompositeAsync(preview.PreviewToken, CompositeAdmission.AdmitAll, CancellationToken.None)
            : await RefactoringService.ApplyRefactoringAsync(preview.PreviewToken, "ref_return_apply", CancellationToken.None);
        Assert.IsTrue(applied.Success, applied.Error);
        await workspace.ReloadAsync();

        var reloaded = WorkspaceManager.GetCurrentSolution(workspace.WorkspaceId);
        await AssertRefContractAsync(reloaded, route == "standalone" ? "SampleLib" : "Contracts");
        await TestInfrastructure.InterfaceExtractionTestContext.AssertCompilesAsync(reloaded);
        await AssertConsumerWiredAsync(reloaded, route);
        await AssertRefCallThroughInterfaceCompilesAsync(reloaded);
    }

    [TestMethod]
    [DataRow("prefix")]
    [DataRow("parent")]
    [DataRow("root")]
    [DataRow("case")]
    [DataRow("descendant")]
    public void Interface_Directory_Inference_Only_Uses_Project_Descendants(string shape)
    {
        using var workspace = new Microsoft.CodeAnalysis.AdhocWorkspace();
        var root = Path.Combine(Path.GetTempPath(), "interface-inference-" + Guid.NewGuid().ToString("N"), "Project");
        var path = shape switch
        {
            "prefix" => Path.Combine(root + "2", "Interfaces", "IExternal.cs"),
            "parent" => Path.Combine(root, "..", "Interfaces", "IExternal.cs"),
            "root" => root,
            "case" => Path.Combine(Path.GetDirectoryName(root)!, "project", "Interfaces", "IExternal.cs"),
            _ => Path.Combine(root, "Interfaces", "IInside.cs")
        };
        var projectId = Microsoft.CodeAnalysis.ProjectId.CreateNewId();
        var solution = workspace.CurrentSolution
            .AddProject(Microsoft.CodeAnalysis.ProjectInfo.Create(projectId, Microsoft.CodeAnalysis.VersionStamp.Create(),
                "Project", "Project", Microsoft.CodeAnalysis.LanguageNames.CSharp))
            .AddDocument(Microsoft.CodeAnalysis.DocumentId.CreateNewId(projectId), "Interface.cs",
                Microsoft.CodeAnalysis.Text.SourceText.From("interface IInside {}"), filePath: path);
        var method = typeof(RoslynMcp.Roslyn.Services.CrossProjectRefactoringService).GetMethod(
            "ResolvePreferredInterfaceSubdirectory", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        var result = method.Invoke(null, [solution.GetProject(projectId)!, root]);
        Assert.AreEqual(shape == "descendant" || shape == "case" && OperatingSystem.IsWindows()
            ? Path.Combine(root, "Interfaces") : root, result);
    }

}
