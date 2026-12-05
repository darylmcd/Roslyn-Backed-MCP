using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using RoslynMcp.Roslyn.Services;
using RoslynMcp.Tests.Helpers;

namespace RoslynMcp.Tests;

[TestClass]
public sealed class TypeConsumerPaginationWireTests : IsolatedWorkspaceTestBase
{
    private const string Tool = "find_type_consumers";
    private const string FiveFileType = "SampleLib.PaginationFiveFileType";
    private const string ThirtyFourFileType = "SampleLib.PaginationThirtyFourFileType";
    private const string UnusedType = "SampleLib.PaginationUnusedType";

    [ClassInitialize]
    public static void ClassInit(TestContext _) => InitializeServices();

    [ClassCleanup]
    public static void ClassCleanup() => DisposeServices();

    [TestMethod]
    [DataRow("2025-11-25")]
    [DataRow("2026-07-28")]
    public async Task FindTypeConsumers_ReportsCompleteFileCountWithoutChangingExistingWireFields(string version)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        await File.WriteAllTextAsync(workspace.GetPath("SampleLib", "PaginationTargets.cs"),
            """
            namespace SampleLib;
            public sealed class PaginationFiveFileType { }
            public sealed class PaginationThirtyFourFileType { }
            public sealed class PaginationUnusedType { }
            """);
        for (var index = 1; index <= 34; index++)
        {
            var consumerName = $"PaginationConsumer{index:D2}";
            var fiveTypeUse = index <= 5 ? "public PaginationFiveFileType? Five;" : string.Empty;
            var extra = index switch
            {
                5 => "public PaginationFiveFileType? SecondFive;",
                34 => "public PaginationThirtyFourFileType? Second;",
                _ => string.Empty,
            };
            await File.WriteAllTextAsync(workspace.GetPath("SampleLib", consumerName + ".cs"),
                $"namespace SampleLib; public sealed class {consumerName} {{ public PaginationThirtyFourFileType? First; {fiveTypeUse} {extra} }}");
        }

        var requests = new ConcurrentQueue<string>();
        await using var harness = await CreateHarnessAsync("type-consumer-pagination", version, workspace, requests);

        Assert.AreEqual(version, harness.Client.NegotiatedProtocolVersion);
        var prior = harness.RawServerMessages.Count;
        await harness.Client.ListToolsAsync(new ListToolsRequestParams(), CancellationToken.None);
        var schemaFrame = CaptureResponse(harness, requests, version, prior, "tool-catalog", summarizeCatalog: true);
        var declarations = schemaFrame["result"]!["tools"]!.AsArray().Select(node => node!.AsObject()).ToArray();

        prior = harness.RawServerMessages.Count;
        await harness.Client.CallToolAsync("workspace_load",
            Args(("path", workspace.SolutionPath), ("autoRestore", false), ("prewarm", false)), cancellationToken: CancellationToken.None);
        var loadFrame = CaptureResponse(harness, requests, version, prior, "workspace-load");
        var loaded = ReadPayload(loadFrame, version, isError: false);
        var id = loaded["workspaceId"]!.GetValue<string>();

        var five = await CallAsync(Tool, "five-limit-two", Args(("workspaceId", id), ("typeName", FiveFileType), ("limit", 2)));
        var thirtyFour = await CallAsync(Tool, "thirty-four-limit-three", Args(("workspaceId", id), ("typeName", ThirtyFourFileType), ("limit", 3)));
        var atCap = await CallAsync(Tool, "five-at-cap", Args(("workspaceId", id), ("typeName", FiveFileType), ("limit", 5)));
        var belowCap = await CallAsync(Tool, "five-below-cap", Args(("workspaceId", id), ("typeName", FiveFileType), ("limit", 6)));
        var defaultCap = await CallAsync(Tool, "thirty-four-default-cap", Args(("workspaceId", id), ("typeName", ThirtyFourFileType)));
        var none = await CallAsync(Tool, "zero-files", Args(("workspaceId", id), ("typeName", UnusedType), ("limit", 3)));
        var badLimit = await CallAsync(Tool, "bad-limit", Args(("workspaceId", id), ("typeName", FiveFileType), ("limit", 0)));
        var badName = await CallAsync(Tool, "blank-name-before-bad-limit", Args(("workspaceId", id), ("typeName", " "), ("limit", 0)));
        var unknown = await CallAsync(Tool, "unknown-name", Args(("workspaceId", id), ("typeName", "SampleLib.PaginationMissingType"), ("limit", 3)));
        var stableConsumers = await CallAsync("find_consumers", "stable-consumers",
            Args(("workspaceId", id), ("metadataName", FiveFileType), ("projectFilter", "SampleLib"), ("limit", 2)));
        var stableReferences = await CallAsync("find_references", "stable-references",
            Args(("workspaceId", id), ("metadataName", FiveFileType), ("projectFilter", "SampleLib"), ("limit", 2), ("summary", true)));

        var observedRequests = requests.Select(raw => JsonNode.Parse(raw)!.AsObject()).ToArray();
        if (version == "2026-07-28")
        {
            Assert.IsTrue(observedRequests.Any(request => request["method"]?.GetValue<string>() == "server/discover"));
            Assert.IsFalse(observedRequests.Any(request => request["method"]?.GetValue<string>() == "initialize"));
            foreach (var request in observedRequests.Where(request => request["method"]?.GetValue<string>() == "tools/call"))
            {
                var meta = request["params"]!["_meta"]!.AsObject();
                Assert.AreEqual(version, meta["io.modelcontextprotocol/protocolVersion"]!.GetValue<string>());
                Assert.IsNotNull(meta["io.modelcontextprotocol/clientInfo"]);
                Assert.IsNotNull(meta["io.modelcontextprotocol/clientCapabilities"]);
            }
        }
        else
        {
            Assert.IsTrue(observedRequests.Any(request => request["method"]?.GetValue<string>() == "initialize" &&
                request["params"]?["protocolVersion"]?.GetValue<string>() == version));
            Assert.IsTrue(observedRequests.Any(request => request["method"]?.GetValue<string>() == "notifications/initialized"));
        }

        var advertised = declarations.Single(node => node["name"]!.GetValue<string>() == Tool);
        Assert.IsFalse(advertised.ContainsKey("outputSchema"));
        var inputSchema = advertised["inputSchema"]!.AsObject();
        CollectionAssert.AreEquivalent(new[] { "workspaceId", "typeName", "limit" },
            inputSchema["properties"]!.AsObject().Select(pair => pair.Key).ToArray());
        CollectionAssert.AreEquivalent(new[] { "workspaceId", "typeName" },
            inputSchema["required"]!.AsArray().Select(node => node!.GetValue<string>()).ToArray());
        Assert.AreEqual(100, inputSchema["properties"]!["limit"]!["default"]!.GetValue<int>());

        AssertRefusal(badLimit, version, "InvalidArgument", "ArgumentException", "limit must be >= 1.", "limit");
        AssertRefusal(badName, version, "InvalidArgument", "ArgumentException", "typeName must be non-empty.", "typeName");
        AssertRefusal(unknown, version, "NotFound", "KeyNotFoundException",
            "The requested item was not found. Ensure the workspace is loaded and the identifier is correct.", null);

        var consumersPayload = ReadPayload(stableConsumers, version, isError: false);
        CollectionAssert.AreEquivalent(new[] { "targetSymbol", "consumers", "summary", "offset", "limit", "hasMore", "totals", "_meta" },
            consumersPayload.Select(pair => pair.Key).ToArray());
        Assert.HasCount(2, consumersPayload["consumers"]!.AsArray());
        Assert.AreEqual(5, consumersPayload["totals"]!["consumers"]!.GetValue<int>());
        Assert.IsTrue(consumersPayload["hasMore"]!.GetValue<bool>());

        var referencesPayload = ReadPayload(stableReferences, version, isError: false);
        CollectionAssert.AreEquivalent(new[] { "count", "totalCount", "hasMore", "offset", "limit", "summary", "items", "_meta", "nextOffset" },
            referencesPayload.Select(pair => pair.Key).ToArray());
        Assert.AreEqual(2, referencesPayload["count"]!.GetValue<int>());
        Assert.AreEqual(6, referencesPayload["totalCount"]!.GetValue<int>());
        Assert.AreEqual(2, referencesPayload["nextOffset"]!.GetValue<int>());
        Assert.IsTrue(referencesPayload["hasMore"]!.GetValue<bool>());

        var completeFive = new[] { 5, 1, 2, 3, 4 };
        var completeThirtyFour = new[] { 34 }.Concat(Enumerable.Range(1, 33)).ToArray();
        var pages = new (string Label, JsonObject Frame, int Total, int[] ExpectedOrder)[]
        {
            ("five-limit-two", five, 5, [5, 1]),
            ("thirty-four-limit-three", thirtyFour, 34, [34, 1, 2]),
            ("five-at-cap", atCap, 5, completeFive),
            ("five-below-cap", belowCap, 5, completeFive),
            ("thirty-four-default-cap", defaultCap, 34, completeThirtyFour),
            ("zero-files", none, 0, []),
        };
        var metadataFailures = new List<string>();
        foreach (var page in pages)
        {
            var payload = ReadPayload(page.Frame, version, isError: false);
            var items = payload["items"]!.AsArray();
            Assert.AreEqual(page.ExpectedOrder.Length, payload["count"]!.GetValue<int>(), page.Label);
            CollectionAssert.AreEqual(page.ExpectedOrder.Select(index => $"PaginationConsumer{index:D2}.cs").ToArray(),
                items.Select(item => Path.GetFileName(item!["filePath"]!.GetValue<string>())).ToArray(), page.Label);
            for (var index = 0; index < items.Count; index++)
            {
                var item = items[index]!.AsObject();
                CollectionAssert.AreEquivalent(new[] { "filePath", "kinds", "count" }, item.Select(pair => pair.Key).ToArray(), page.Label);
                CollectionAssert.AreEqual(new[] { "field" }, item["kinds"]!.AsArray().Select(kind => kind!.GetValue<string>()).ToArray());
                Assert.AreEqual(index == 0 ? 2 : 1, item["count"]!.GetValue<int>(), page.Label);
            }

            if (payload["totalCount"]?.GetValue<int>() != page.Total ||
                payload["hasMore"]?.GetValue<bool>() != (page.ExpectedOrder.Length < page.Total))
            {
                metadataFailures.Add($"{page.Label}: expected totalCount={page.Total}, hasMore={page.ExpectedOrder.Length < page.Total}; got totalCount={payload["totalCount"]}, hasMore={payload["hasMore"]}");
                continue;
            }
            CollectionAssert.AreEquivalent(new[] { "count", "totalCount", "hasMore", "items", "_meta" },
                payload.Select(pair => pair.Key).ToArray(), page.Label);
        }

        Assert.HasCount(0, metadataFailures, string.Join(Environment.NewLine, metadataFailures));

        Task<JsonObject> CallAsync(string tool, string label, Dictionary<string, object?> arguments) =>
            CaptureToolCallAsync(harness, requests, version, tool, label, arguments);
    }

    [TestMethod]
    [DataRow("2025-11-25")]
    [DataRow("2026-07-28")]
    public async Task FindTypeConsumers_ClassifiesOnlyInvokedStaticMembersAsInvocations(string version)
    {
        await using var workspace = CreateIsolatedWorkspaceCopy();
        await File.WriteAllTextAsync(workspace.GetPath("SampleLib", "InvocationTarget.cs"),
            """
            namespace SampleLib;

            public class InvocationTarget : InvocationBase
            {
                public static readonly string Field = "field";
                public static string Property => "property";
                public static readonly System.Func<int> DelegateField = () => 1;
                public static System.Func<int> DelegateProperty => () => 1;
                public static string Call() => "call";
                public static string Call(string value) => value;
                public static string Call(object value) => value.ToString()!;
                public static string Generic<T>() => typeof(T).Name;
                public static class Nested<T>
                {
                    public static int Call() => 1;
                }
            }

            public class InvocationBase
            {
                public static int Inherited() => 1;
            }

            public static class Unrelated<T>
            {
                public static int Call<TArg>() => 1;
            }
            """);

        var fixtureCases = new (string Name, string Body, string Kind)[]
        {
            ("FieldArgument", "return string.Concat(InvocationTarget.Field);", "other"),
            ("PropertyRead", "return InvocationTarget.Property;", "other"),
            ("MethodGroup", "return (System.Func<string>)InvocationTarget.Call;", "other"),
            ("FieldReceiver", "return InvocationTarget.Field.Trim();", "other"),
            ("PropertyReceiver", "return InvocationTarget.Property.Trim();", "other"),
            ("DelegateField", "return InvocationTarget.DelegateField();", "other"),
            ("DelegateProperty", "return InvocationTarget.DelegateProperty();", "other"),
            ("ReceiverTypeArgument", "return Unrelated<InvocationTarget>.Call<string>();", "other"),
            ("MethodTypeArgument", "return Unrelated<string>.Call<InvocationTarget>();", "other"),
            ("StaticCall", "return InvocationTarget.Call();", "invocation"),
            ("NamespaceAlias", "return Lib.InvocationTarget.Call();", "invocation"),
            ("GlobalQualified", "return global::SampleLib.InvocationTarget.Call();", "invocation"),
            ("NestedGeneric", "return InvocationTarget.Nested<string>.Call();", "invocation"),
            ("FullyQualifiedNested", "return global::SampleLib.InvocationTarget.Nested<string>.Call();", "invocation"),
            ("StaticGenericMethod", "return InvocationTarget.Generic<string>();", "invocation"),
            ("FollowedByCall", "return InvocationTarget.Call().Trim();", "invocation"),
            ("InheritedCall", "return InvocationTarget.Inherited();", "invocation"),
            ("DynamicArgument", "dynamic value = \"call\"; return InvocationTarget.Call(value);", "invocation"),
        };
        foreach (var (name, body, _) in fixtureCases)
        {
            await WriteConsumerAsync(name, body);
        }

        await WriteConsumerAsync("Mixed", "return string.Concat(InvocationTarget.Call(), InvocationTarget.Field, InvocationTarget.Property);");
        await WriteConsumerAsync("PredefinedReceiver", """return int.Parse("1");""");
        await WriteConsumerAsync("QualifiedPredefinedReceiver", """return System.Int32.Parse("1");""");
        var linkedPath = await WriteLinkedConsumerAsync(workspace);

        var requests = new ConcurrentQueue<string>();
        await using var harness = await CreateHarnessAsync("type-consumer-invocations", version, workspace, requests);
        Assert.AreEqual(version, harness.Client.NegotiatedProtocolVersion);
        var loaded = await CallAsync("workspace_load", "kind-workspace-load",
            Args(("path", workspace.SolutionPath), ("autoRestore", false), ("prewarm", false)));
        var id = loaded["workspaceId"]!.GetValue<string>();
        foreach (var projectName in new[] { "SampleLib", "SampleApp" })
        {
            var check = await CallAsync("compile_check", $"kind-compile-{projectName}",
                Args(("workspaceId", id), ("projectName", projectName), ("severity", "Error")));
            var evidence = check.ToJsonString();
            Assert.AreEqual("project", check["actualScope"]!.GetValue<string>(), evidence);
            Assert.IsTrue(check["success"]!.GetValue<bool>(), evidence);
            Assert.AreEqual(1, check["completedProjects"]!.GetValue<int>(), evidence);
            Assert.AreEqual(1, check["totalProjects"]!.GetValue<int>(), evidence);
            Assert.AreEqual(0, check["errorCount"]!.GetValue<int>(), evidence);
            Assert.HasCount(0, check["diagnostics"]!.AsArray(), evidence);
        }

        var result = await CallAsync(Tool, "invocation-kinds",
            Args(("workspaceId", id), ("typeName", "SampleLib.InvocationTarget")));
        var predefined = await CallAsync(Tool, "predefined-invocation-kinds",
            Args(("workspaceId", id), ("typeName", "System.Int32")));

        var expectedCount = fixtureCases.Length + 2;
        Assert.AreEqual(expectedCount, result["count"]!.GetValue<int>());
        Assert.AreEqual(expectedCount, result["totalCount"]!.GetValue<int>());
        Assert.IsFalse(result["hasMore"]!.GetValue<bool>());
        var items = result["items"]!.AsArray();
        Assert.HasCount(expectedCount, items);
        var orderedPaths = fixtureCases.Select(fixture => ConsumerPath(fixture.Name))
            .OrderBy(path => path, StringComparer.Ordinal).Prepend(linkedPath).Prepend(ConsumerPath("Mixed"));
        CollectionAssert.AreEqual(orderedPaths.ToArray(),
            items.Select(item => item!["filePath"]!.GetValue<string>()).ToArray());

        var kindFailures = new List<string>();
        foreach (var (name, _, kind) in fixtureCases)
        {
            CheckKinds(result, ConsumerPath(name), 1, kind);
        }
        CheckKinds(result, ConsumerPath("Mixed"), 3, "invocation", "other");
        CheckKinds(result, linkedPath, 2, "field", "invocation");
        CheckKinds(predefined, ConsumerPath("PredefinedReceiver"), 1, "invocation");
        CheckKinds(predefined, ConsumerPath("QualifiedPredefinedReceiver"), 1, "invocation");
        Assert.HasCount(0, kindFailures, string.Join(Environment.NewLine, kindFailures));

        string ConsumerPath(string name) => workspace.GetPath("SampleLib", name + "Consumer.cs");

        Task WriteConsumerAsync(string name, string body) =>
            File.WriteAllTextAsync(ConsumerPath(name),
                $$"""
                using Lib = SampleLib;
                namespace SampleLib;
                public static class {{name}}Consumer
                {
                    public static object Read() { {{body}} }
                }
                """);

        async Task<JsonObject> CallAsync(string tool, string label, Dictionary<string, object?> arguments) =>
            ReadPayload(await CaptureToolCallAsync(harness, requests, version, tool, label, arguments), version, isError: false);

        void CheckKinds(JsonObject payload, string path, int count, params string[] expected)
        {
            var item = payload["items"]!.AsArray().Single(node => node!["filePath"]!.GetValue<string>() == path)!.AsObject();
            CollectionAssert.AreEquivalent(new[] { "filePath", "kinds", "count" }, item.Select(pair => pair.Key).ToArray(), path);
            Assert.AreEqual(count, item["count"]!.GetValue<int>(), path);
            var actual = item["kinds"]!.AsArray().Select(node => node!.GetValue<string>());
            if (!expected.SequenceEqual(actual, StringComparer.Ordinal))
            {
                kindFailures.Add($"{Path.GetFileName(path)} expected [{string.Join(", ", expected)}], got [{string.Join(", ", actual)}]");
            }
        }
    }

    private static async Task<string> WriteLinkedConsumerAsync(IsolatedWorkspaceScope workspace)
    {
        const string linkedName = "LinkedInvocationConsumer.cs";
        var linkedPath = workspace.GetPath(linkedName);
        await File.WriteAllTextAsync(linkedPath,
            """
            namespace SampleLib;
            public sealed class LinkedInvocationConsumer
            {
            #if LINKED_FIELD
                public InvocationTarget? Field;
            #else
                public static string Read() => InvocationTarget.Call();
            #endif
            }
            """);

        foreach (var projectName in new[] { "SampleLib", "SampleApp" })
        {
            var projectPath = workspace.GetPath(projectName, projectName + ".csproj");
            var project = XDocument.Load(projectPath);
            project.Root!.Add(new XElement("ItemGroup", new XElement("Compile",
                new XAttribute("Include", $"../{linkedName}"), new XAttribute("Link", linkedName))));
            if (projectName == "SampleLib")
            {
                project.Root.Add(new XElement("PropertyGroup",
                    new XElement("DefineConstants", "$(DefineConstants);LINKED_FIELD")));
            }
            project.Save(projectPath);
        }
        return linkedPath;
    }

    private static Task<InMemoryMcpClientServerHarness> CreateHarnessAsync(
        string name, string version, IsolatedWorkspaceScope workspace, ConcurrentQueue<string> requests) =>
        ProductionParityMcpHarness.CreateAsync(name, version, services =>
        {
            services.AddSingleton(new SecurityOptions { SanctionedRoots = [workspace.RootPath] });
            services.AddMcpServer().WithMessageFilters(filters => filters.AddIncomingFilter(next => async (context, ct) =>
            {
                requests.Enqueue(JsonSerializer.Serialize(context.JsonRpcMessage, McpJsonUtilities.DefaultOptions));
                await next(context, ct);
            }));
        });

    private static async Task<JsonObject> CaptureToolCallAsync(
        InMemoryMcpClientServerHarness harness, ConcurrentQueue<string> requests, string version,
        string tool, string label, Dictionary<string, object?> arguments)
    {
        var before = harness.RawServerMessages.Count;
        await harness.Client.CallToolAsync(tool, arguments, cancellationToken: CancellationToken.None);
        return CaptureResponse(harness, requests, version, before, label);
    }

    private static JsonObject CaptureResponse(
        InMemoryMcpClientServerHarness harness, ConcurrentQueue<string> requests, string version,
        int before, string label, bool summarizeCatalog = false)
    {
        var rawResponse = harness.RawServerMessages.Skip(before)
            .Select(raw => JsonNode.Parse(raw)!.AsObject())
            .Single(node => node.ContainsKey("id") && (node.ContainsKey("result") || node.ContainsKey("error")));
        var request = requests.Select(raw => JsonNode.Parse(raw)!.AsObject())
            .Single(node => node.ContainsKey("method") && JsonNode.DeepEquals(node["id"], rawResponse["id"]));
        Console.WriteLine($"PAGINATION-WIRE {version} {label} request {request.ToJsonString()}");
        if (summarizeCatalog)
        {
            var selected = rawResponse["result"]!["tools"]!.AsArray()
                .Where(node => node!["name"]!.GetValue<string>() is Tool or "find_consumers" or "find_references");
            var catalogView = rawResponse.DeepClone().AsObject();
            catalogView["result"]!["tools"] = new JsonArray(selected.Select(node => node!.DeepClone()).ToArray());
            Console.WriteLine($"PAGINATION-WIRE {version} {label} response {catalogView.ToJsonString()}");
        }
        else
        {
            Console.WriteLine($"PAGINATION-WIRE {version} {label} response {rawResponse.ToJsonString()}");
        }
        return rawResponse;
    }

    private static JsonObject ReadPayload(JsonObject frame, string version, bool isError)
    {
        var raw = frame.ToJsonString();
        Assert.IsNull(frame["error"], raw);
        var result = frame["result"]!.AsObject();
        Assert.AreEqual(isError, result["isError"]?.GetValue<bool>() == true, raw);
        if (version == "2026-07-28")
        {
            Assert.AreEqual("complete", result["resultType"]?.GetValue<string>(), raw);
            Assert.IsNotNull(result["_meta"]?["io.modelcontextprotocol/serverInfo"], raw);
        }
        else
        {
            Assert.IsFalse(result.ContainsKey("resultType"), raw);
        }
        var content = result["content"]!.AsArray();
        Assert.HasCount(1, content, raw);
        Assert.AreEqual("text", content[0]!["type"]!.GetValue<string>(), raw);
        var payload = JsonNode.Parse(content[0]!["text"]!.GetValue<string>())!.AsObject();
        if (isError || (payload.ContainsKey("items") && !payload.ContainsKey("offset")))
        {
            Assert.IsFalse(result.ContainsKey("structuredContent"), raw);
        }
        return payload;
    }

    private static void AssertRefusal(JsonObject frame, string version, string category, string exceptionType, string message, string? parameter)
    {
        var payload = ReadPayload(frame, version, isError: true);
        Assert.AreEqual(category, payload["category"]!.GetValue<string>());
        Assert.AreEqual(Tool, payload["tool"]!.GetValue<string>());
        Assert.AreEqual(exceptionType, payload["exceptionType"]!.GetValue<string>());
        Assert.AreEqual(message, payload["message"]!.GetValue<string>());
        Assert.IsFalse(payload.ContainsKey("totalCount") || payload.ContainsKey("hasMore"));
        if (parameter is null)
        {
            Assert.IsFalse(payload.ContainsKey("schemaHint"));
        }
        else
        {
            StringAssert.StartsWith(payload["schemaHint"]!.GetValue<string>(), $"{Tool}({parameter}:");
        }
    }

    private static Dictionary<string, object?> Args(params (string Name, object? Value)[] values) =>
        values.ToDictionary(value => value.Name, value => value.Value, StringComparer.Ordinal);
}
