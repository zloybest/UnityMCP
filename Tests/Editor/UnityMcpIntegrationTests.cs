using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEngine;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;

[Explicit("Long-running MCP integration suite; excluded from regular EditMode runs.")]
public class UnityMcpIntegrationTests
{
    private static string endpoint = $"http://127.0.0.1:{UnityMCPProjectSettings.DefaultPort}/";
    private const string TempSceneFolder = "Assets/__UnityMcpIntegrationTemp";
    private const int RequestTimeoutMs = 120000;
    private const int MaxRequestAttempts = 3;
    private const string MutationPolicyEditorPrefsKey = "UnityMCP.MutationPolicy";
    private const string ConfirmWriteAllowlistEditorPrefsKey = "UnityMCP.ConfirmWriteAllowlist";
    private string rootPath;
    private string tempPrefabPath;
    private bool tempPrefabCreatedByTest;
    private string tempScenePath;
    private bool tempSceneCreatedByTest;
    private bool tempSceneFolderCreated;
    private bool originalWasSafeUntitledScene;
    private NewSceneSetup originalUntitledSceneSetup;
    private bool serverWasRunning;
    private SceneSetup[] originalSceneSetup;
    private UnityEngine.Object[] originalSelection;
    private GlobalObjectId[] originalSelectionIds;
    private UnityEngine.Object originalActiveSelection;
    private GlobalObjectId originalActiveSelectionId;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        ResetFixtureState();
        serverWasRunning = UnityMCPServer.GetStatusSnapshot().isRunning;
        CaptureAndReplaceEditorScene();
    }

    [SetUp]
    public void SetUp()
    {
        ResetPerTestState();
        ResetFixtureScene();
        endpoint = $"http://127.0.0.1:{UnityMCPProjectSettings.instance.Port}/";
        UnityMCPServer.Start();
        WaitForServerReady();
        tempPrefabPath = $"{TempSceneFolder}/__UnityMcpIntegrationTemp_{Guid.NewGuid():N}.prefab";
        Assert.IsNull(
            AssetDatabase.LoadAssetAtPath<UnityEngine.Object>(tempPrefabPath),
            $"Generated temp prefab path unexpectedly exists: {tempPrefabPath}");
        rootPath = string.Empty;
    }

    [TearDown]
    public void TearDown()
    {
        try
        {
            EnsureTempPrefabDeleted();
        }
        finally
        {
            ResetFixtureScene();
        }
    }

    [OneTimeTearDown]
    public void OneTimeTearDown()
    {
        try
        {
            EnsureTempPrefabDeleted();
        }
        finally
        {
            try
            {
                RestoreEditorScene();
            }
            finally
            {
                if (!serverWasRunning)
                {
                    UnityMCPServer.Stop();
                }
            }
        }
    }

    [Test]
    public async Task ToolsList_ExposesTypedInputSchema()
    {
        JObject response = await SendJsonRpcAsync(new JObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = "tools/list",
            ["params"] = new JObject()
        });

        JArray tools = response["result"]?["tools"] as JArray;
        Assert.IsNotNull(tools);

        JObject createTool = tools
            .Cast<JObject>()
            .FirstOrDefault(t => string.Equals(t.Value<string>("name"), "prefab_create_object", StringComparison.Ordinal));
        Assert.IsNotNull(createTool);

        JObject schema = createTool["inputSchema"] as JObject;
        Assert.IsNotNull(schema);
        Assert.AreEqual("object", schema.Value<string>("type"));
        Assert.AreEqual(false, schema.Value<bool>("additionalProperties"));

        JArray required = schema["required"] as JArray;
        Assert.IsNotNull(required);
        Assert.IsTrue(required.Any(r => string.Equals(r?.ToString(), "prefabPath", StringComparison.Ordinal)));
        Assert.IsTrue(required.Any(r => string.Equals(r?.ToString(), "name", StringComparison.Ordinal)));

        JObject createGameObjectTool = tools
            .Cast<JObject>()
            .FirstOrDefault(t => string.Equals(t.Value<string>("name"), "create_gameobject", StringComparison.Ordinal));
        Assert.IsNotNull(createGameObjectTool);
        JArray primitiveTypeEnum = createGameObjectTool?["inputSchema"]?["properties"]?["primitiveType"]?["enum"] as JArray;
        Assert.IsNotNull(primitiveTypeEnum);
        Assert.IsTrue(primitiveTypeEnum.Any(v => string.Equals(v?.ToString(), "UIEmpty", StringComparison.Ordinal)));

        JObject findTool = tools
            .Cast<JObject>()
            .FirstOrDefault(t => string.Equals(t.Value<string>("name"), "find_gameobjects", StringComparison.Ordinal));
        Assert.IsNotNull(findTool);
        JArray searchMethodEnum = findTool?["inputSchema"]?["properties"]?["searchMethod"]?["enum"] as JArray;
        Assert.IsNotNull(searchMethodEnum);
        Assert.IsTrue(searchMethodEnum.Any(v => string.Equals(v?.ToString(), "component", StringComparison.Ordinal)));

        JObject setTransformTool = tools
            .Cast<JObject>()
            .FirstOrDefault(t => string.Equals(t.Value<string>("name"), "set_transform", StringComparison.Ordinal));
        Assert.IsNotNull(setTransformTool);
        string vectorPattern = setTransformTool?["inputSchema"]?["properties"]?["position"]?["pattern"]?.ToString();
        Assert.IsFalse(string.IsNullOrWhiteSpace(vectorPattern));

        JObject runTestsTool = tools
            .Cast<JObject>()
            .FirstOrDefault(t => string.Equals(t.Value<string>("name"), "run_tests", StringComparison.Ordinal));
        Assert.IsNotNull(runTestsTool);
        Assert.AreEqual("boolean", runTestsTool?["inputSchema"]?["properties"]?["includePerformanceTests"]?["type"]?.ToString());

        JObject runTestsFilteredTool = tools
            .Cast<JObject>()
            .FirstOrDefault(t => string.Equals(t.Value<string>("name"), "run_tests_filtered", StringComparison.Ordinal));
        Assert.IsNotNull(runTestsFilteredTool);
        Assert.AreEqual("boolean", runTestsFilteredTool?["inputSchema"]?["properties"]?["includePerformanceTests"]?["type"]?.ToString());

        Assert.IsTrue(tools.Any(t => string.Equals(t?["name"]?.ToString(), "play_state", StringComparison.Ordinal)));
        Assert.IsTrue(tools.Any(t => string.Equals(t?["name"]?.ToString(), "play_start", StringComparison.Ordinal)));
        Assert.IsTrue(tools.Any(t => string.Equals(t?["name"]?.ToString(), "play_stop", StringComparison.Ordinal)));
        Assert.IsTrue(tools.Any(t => string.Equals(t?["name"]?.ToString(), "play_pause", StringComparison.Ordinal)));
        Assert.IsTrue(tools.Any(t => string.Equals(t?["name"]?.ToString(), "play_step", StringComparison.Ordinal)));
        Assert.IsTrue(tools.Any(t => string.Equals(t?["name"]?.ToString(), "input_sequence_start", StringComparison.Ordinal)));
        Assert.IsTrue(tools.Any(t => string.Equals(t?["name"]?.ToString(), "input_sequence_status", StringComparison.Ordinal)));
        Assert.IsTrue(tools.Any(t => string.Equals(t?["name"]?.ToString(), "input_sequence_cancel", StringComparison.Ordinal)));
        Assert.IsTrue(tools.Any(t => string.Equals(t?["name"]?.ToString(), "devtools_toggle_f3", StringComparison.Ordinal)));
        Assert.IsTrue(tools.Any(t => string.Equals(t?["name"]?.ToString(), "devtools_toggle_f4", StringComparison.Ordinal)));
        Assert.IsTrue(tools.Any(t => string.Equals(t?["name"]?.ToString(), "capture_game_view", StringComparison.Ordinal)));
        Assert.IsTrue(tools.Any(t => string.Equals(t?["name"]?.ToString(), "create_gameobject", StringComparison.Ordinal)));
        Assert.IsTrue(tools.Any(t => string.Equals(t?["name"]?.ToString(), "create_prefab", StringComparison.Ordinal)));
        Assert.IsTrue(tools.Any(t => string.Equals(t?["name"]?.ToString(), "create_prefab_variant", StringComparison.Ordinal)));
        Assert.IsTrue(tools.Any(t => string.Equals(t?["name"]?.ToString(), "instantiate_prefab_in_scene", StringComparison.Ordinal)));
        Assert.IsTrue(tools.Any(t => string.Equals(t?["name"]?.ToString(), "delete_gameobject", StringComparison.Ordinal)));
        Assert.IsTrue(tools.Any(t => string.Equals(t?["name"]?.ToString(), "rename_gameobject", StringComparison.Ordinal)));
        Assert.IsTrue(tools.Any(t => string.Equals(t?["name"]?.ToString(), "parent_gameobject", StringComparison.Ordinal)));
        Assert.IsTrue(tools.Any(t => string.Equals(t?["name"]?.ToString(), "set_layer", StringComparison.Ordinal)));
        Assert.IsTrue(tools.Any(t => string.Equals(t?["name"]?.ToString(), "set_tag", StringComparison.Ordinal)));
        Assert.IsTrue(tools.Any(t => string.Equals(t?["name"]?.ToString(), "list_gameobjects", StringComparison.Ordinal)));
        Assert.IsTrue(tools.Any(t => string.Equals(t?["name"]?.ToString(), "get_gameobject_full", StringComparison.Ordinal)));
        Assert.IsTrue(tools.Any(t => string.Equals(t?["name"]?.ToString(), "find_asset_references", StringComparison.Ordinal)));
        Assert.IsTrue(tools.Any(t => string.Equals(t?["name"]?.ToString(), "net_start_host", StringComparison.Ordinal)));
        Assert.IsTrue(tools.Any(t => string.Equals(t?["name"]?.ToString(), "net_start_client", StringComparison.Ordinal)));
        Assert.IsTrue(tools.Any(t => string.Equals(t?["name"]?.ToString(), "net_shutdown", StringComparison.Ordinal)));
        Assert.IsTrue(tools.Any(t => string.Equals(t?["name"]?.ToString(), "net_status", StringComparison.Ordinal)));
        Assert.IsTrue(tools.Any(t => string.Equals(t?["name"]?.ToString(), "net_list_spawned_objects", StringComparison.Ordinal)));
        Assert.IsTrue(tools.Any(t => string.Equals(t?["name"]?.ToString(), "net_metrics_snapshot", StringComparison.Ordinal)));
        Assert.IsTrue(tools.Any(t => string.Equals(t?["name"]?.ToString(), "profiler_capture_start", StringComparison.Ordinal)));
        Assert.IsTrue(tools.Any(t => string.Equals(t?["name"]?.ToString(), "profiler_capture_stop", StringComparison.Ordinal)));
        Assert.IsTrue(tools.Any(t => string.Equals(t?["name"]?.ToString(), "profiler_worst_cpu_frames", StringComparison.Ordinal)));
        Assert.IsTrue(tools.Any(t => string.Equals(t?["name"]?.ToString(), "profiler_worst_gc_frames", StringComparison.Ordinal)));
        Assert.IsTrue(tools.Any(t => string.Equals(t?["name"]?.ToString(), "memory_snapshot", StringComparison.Ordinal)));
        Assert.IsTrue(tools.Any(t => string.Equals(t?["name"]?.ToString(), "memory_diff", StringComparison.Ordinal)));
        Assert.IsTrue(tools.Any(t => string.Equals(t?["name"]?.ToString(), "run_tests_filtered", StringComparison.Ordinal)));
        Assert.IsTrue(tools.Any(t => string.Equals(t?["name"]?.ToString(), "build_player", StringComparison.Ordinal)));
        Assert.IsTrue(tools.Any(t => string.Equals(t?["name"]?.ToString(), "build_status", StringComparison.Ordinal)));
        Assert.IsTrue(tools.Any(t => string.Equals(t?["name"]?.ToString(), "open_test_results", StringComparison.Ordinal)));
        Assert.IsTrue(tools.Any(t => string.Equals(t?["name"]?.ToString(), "scene_list_opened", StringComparison.Ordinal)));
        Assert.IsTrue(tools.Any(t => string.Equals(t?["name"]?.ToString(), "scene_set_active", StringComparison.Ordinal)));
        Assert.IsTrue(tools.Any(t => string.Equals(t?["name"]?.ToString(), "scene_unload", StringComparison.Ordinal)));
        Assert.IsTrue(tools.Any(t => string.Equals(t?["name"]?.ToString(), "scene_create", StringComparison.Ordinal)));
        Assert.IsTrue(tools.Any(t => string.Equals(t?["name"]?.ToString(), "scene_get_data", StringComparison.Ordinal)));
        Assert.IsTrue(tools.Any(t => string.Equals(t?["name"]?.ToString(), "scene_validate", StringComparison.Ordinal)));
        Assert.IsTrue(tools.Any(t => string.Equals(t?["name"]?.ToString(), "assets_find", StringComparison.Ordinal)));
        Assert.IsTrue(tools.Any(t => string.Equals(t?["name"]?.ToString(), "assets_create", StringComparison.Ordinal)));
        Assert.IsTrue(tools.Any(t => string.Equals(t?["name"]?.ToString(), "assets_material_create", StringComparison.Ordinal)));
        Assert.IsTrue(tools.Any(t => string.Equals(t?["name"]?.ToString(), "assets_shader_list_all", StringComparison.Ordinal)));
        Assert.IsTrue(tools.Any(t => string.Equals(t?["name"]?.ToString(), "assets_get_data", StringComparison.Ordinal)));
        Assert.IsTrue(tools.Any(t => string.Equals(t?["name"]?.ToString(), "assets_create_folder", StringComparison.Ordinal)));
        Assert.IsTrue(tools.Any(t => string.Equals(t?["name"]?.ToString(), "assets_copy", StringComparison.Ordinal)));
        Assert.IsTrue(tools.Any(t => string.Equals(t?["name"]?.ToString(), "assets_move", StringComparison.Ordinal)));
        Assert.IsTrue(tools.Any(t => string.Equals(t?["name"]?.ToString(), "assets_delete", StringComparison.Ordinal)));
        Assert.IsTrue(tools.Any(t => string.Equals(t?["name"]?.ToString(), "editor_selection_get", StringComparison.Ordinal)));
        Assert.IsTrue(tools.Any(t => string.Equals(t?["name"]?.ToString(), "editor_selection_set", StringComparison.Ordinal)));
        Assert.IsTrue(tools.Any(t => string.Equals(t?["name"]?.ToString(), "component_get", StringComparison.Ordinal)));
        Assert.IsTrue(tools.Any(t => string.Equals(t?["name"]?.ToString(), "component_list", StringComparison.Ordinal)));
        Assert.IsTrue(tools.Any(t => string.Equals(t?["name"]?.ToString(), "gameobject_duplicate", StringComparison.Ordinal)));
        Assert.IsTrue(tools.Any(t => string.Equals(t?["name"]?.ToString(), "tags_layers_list", StringComparison.Ordinal)));
    }

    [Test]
    public async Task ResourcesRead_Status_ReturnsSnapshotPayload()
    {
        JObject response = await SendJsonRpcAsync(new JObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 2,
            ["method"] = "resources/read",
            ["params"] = new JObject
            {
                ["uri"] = "unitymcp://status"
            }
        });

        JArray contents = response["result"]?["contents"] as JArray;
        Assert.IsNotNull(contents);
        Assert.GreaterOrEqual(contents.Count, 1);

        JObject content = contents[0] as JObject;
        Assert.IsNotNull(content);
        Assert.AreEqual("unitymcp://status", content.Value<string>("uri"));

        string text = content.Value<string>("text");
        Assert.IsFalse(string.IsNullOrWhiteSpace(text));
        JObject snapshot = JObject.Parse(text);
        Assert.IsNotNull(snapshot["isRunning"]);
        Assert.IsNotNull(snapshot["endpoint"]);
    }

    [Test]
    public async Task ResourcesRead_JournalTail_ReturnsBoundedPayload()
    {
        await SendToolCallAsync("ping", new JObject());

        JObject response = await SendJsonRpcAsync(new JObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 21,
            ["method"] = "resources/read",
            ["params"] = new JObject
            {
                ["uri"] = "unitymcp://journal-tail?lines=7"
            }
        });

        JArray contents = response["result"]?["contents"] as JArray;
        Assert.IsNotNull(contents);
        Assert.GreaterOrEqual(contents.Count, 1);

        JObject content = contents[0] as JObject;
        Assert.IsNotNull(content);
        Assert.AreEqual("unitymcp://journal-tail?lines=7", content.Value<string>("uri"));

        string text = content.Value<string>("text");
        Assert.IsFalse(string.IsNullOrWhiteSpace(text));
        JObject payload = JObject.Parse(text);
        Assert.AreEqual(7, payload.Value<int>("linesRequested"));
        Assert.LessOrEqual(payload.Value<int>("linesReturned"), 7);
        Assert.IsNotNull(payload["entries"]);
    }

    [Test]
    public async Task GetConsole_FiltersByUnitySeverity()
    {
        string marker = $"[UnityMCP console test {Guid.NewGuid():N}]";
        string log = marker + " exception handled, error count is zero";
        string warning = marker + " simulated retry";
        string error = marker + " expected failure";
        Debug.Log(log);
        Debug.LogWarning(warning);
        LogAssert.Expect(LogType.Error, error);
        Debug.LogError(error);

        async Task<JArray> ReadEntries(string types)
        {
            JObject response = await SendToolCallAsync("get_console", new JObject
            {
                ["filterText"] = marker,
                ["logTypes"] = types
            });
            return (JArray)GetStructuredContent(response)["entries"];
        }

        JArray all = await ReadEntries("log,warning,error");
        CollectionAssert.AreEqual(new[] { error, warning, log }, all.Values<string>("message"));
        CollectionAssert.AreEqual(new[] { "error", "warning", "log" }, all.Values<string>("type"));
        Assert.AreEqual(error, (await ReadEntries("error")).Single().Value<string>("message"));
        Assert.AreEqual(warning, (await ReadEntries("warning")).Single().Value<string>("message"));
        Assert.AreEqual(log, (await ReadEntries("log")).Single().Value<string>("message"));

        // An ordinary logged error must not make the current assemblies look stale.
        JObject state = GetStructuredContent(await SendToolCallAsync("get_editor_state", new JObject()));
        Assert.AreEqual(false, state["scriptCompilationFailed"]?.Value<bool>());
    }

    [Test]
    public async Task PrefabCreateDelete_DryRunAndMutationFlow_WorksViaToolsCall()
    {
        CreateTempTestPrefab();

        rootPath = ResolvePrefabRootPath(tempPrefabPath);
        Assert.IsFalse(string.IsNullOrWhiteSpace(rootPath));

        JObject dryRunArgs = new JObject
        {
            ["prefabPath"] = tempPrefabPath,
            ["name"] = "__Phase8Child",
            ["parentPath"] = rootPath,
            ["dryRun"] = true
        };
        JObject dryRunResponse = await SendToolCallAsync("prefab_create_object", dryRunArgs);
        JObject dryRunContent = GetStructuredContent(dryRunResponse);
        Assert.AreEqual(true, dryRunContent.Value<bool>("dryRun"));
        Assert.IsFalse(string.IsNullOrWhiteSpace(dryRunContent.Value<string>("plannedOperation")));
        JArray affected = dryRunContent["estimatedAffectedPaths"] as JArray;
        Assert.IsNotNull(affected);
        Assert.GreaterOrEqual(affected.Count, 1);

        JObject createResponse = await SendToolCallAsync("prefab_create_object", new JObject
        {
            ["prefabPath"] = tempPrefabPath,
            ["name"] = "__Phase8Child",
            ["parentPath"] = rootPath,
            ["timeoutMs"] = 120000
        });
        JObject createContent = GetStructuredContent(createResponse);
        Assert.AreEqual(true, createContent.Value<bool>("created"));
        string createdPath = createContent.Value<string>("createdPath");
        Assert.IsFalse(string.IsNullOrWhiteSpace(createdPath));
        Assert.IsTrue(DoesPrefabContainPath(tempPrefabPath, createdPath), $"Created path not found in prefab hierarchy: {createdPath}");

        JObject deleteResponse = await SendToolCallAsync("prefab_delete_object", new JObject
        {
            ["prefabPath"] = tempPrefabPath,
            ["targetPath"] = createdPath,
            ["timeoutMs"] = 120000
        });
        JObject deleteContent = GetStructuredContent(deleteResponse);
        Assert.AreEqual(true, deleteContent.Value<bool>("deleted"));
        Assert.IsFalse(DoesPrefabContainPath(tempPrefabPath, createdPath), $"Deleted path is still present in prefab hierarchy: {createdPath}");
    }

    [Test]
    public async Task PlayStateAndSceneGameObjectLifecycle_WorksViaToolsCall()
    {
        JObject playStateResponse = await SendToolCallAsync("play_state", new JObject());
        JObject playState = GetStructuredContent(playStateResponse);
        Assert.IsNotNull(playState["isPlaying"]);
        Assert.IsNotNull(playState["willChangePlaymode"]);

        string suffix = Guid.NewGuid().ToString("N");
        string parentName = "__Phase9Parent_" + suffix;
        string childName = "__Phase9Child_" + suffix;
        string renamedChildName = "__Phase9ChildRenamed_" + suffix;

        string parentPath = string.Empty;
        string childPath = string.Empty;
        string renamedPath = string.Empty;

        JObject parentCreateResponse = await SendToolCallAsync("create_gameobject", new JObject
        {
            ["name"] = parentName,
            ["timeoutMs"] = 30000
        });
        JObject parentCreate = GetStructuredContent(parentCreateResponse);
        Assert.AreEqual(true, parentCreate.Value<bool>("created"));
        parentPath = parentCreate.Value<string>("createdPath");
        Assert.IsFalse(string.IsNullOrWhiteSpace(parentPath));

        JObject childCreateResponse = await SendToolCallAsync("create_gameobject", new JObject
        {
            ["name"] = childName,
            ["timeoutMs"] = 30000
        });
        JObject childCreate = GetStructuredContent(childCreateResponse);
        Assert.AreEqual(true, childCreate.Value<bool>("created"));
        childPath = childCreate.Value<string>("createdPath");
        Assert.IsFalse(string.IsNullOrWhiteSpace(childPath));

        JObject reparentResponse = await SendToolCallAsync("parent_gameobject", new JObject
        {
            ["targetPath"] = childPath,
            ["parentPath"] = parentPath,
            ["worldSpace"] = false,
            ["timeoutMs"] = 30000
        });
        JObject reparent = GetStructuredContent(reparentResponse);
        Assert.AreEqual(true, reparent.Value<bool>("reparented"));
        childPath = reparent.Value<string>("childPath");
        Assert.IsTrue(childPath.Contains("/" + childName, StringComparison.Ordinal));

        JObject renameResponse = await SendToolCallAsync("rename_gameobject", new JObject
        {
            ["targetPath"] = childPath,
            ["name"] = renamedChildName,
            ["timeoutMs"] = 30000
        });
        JObject rename = GetStructuredContent(renameResponse);
        Assert.AreEqual(true, rename.Value<bool>("renamed"));
        renamedPath = rename.Value<string>("newPath");
        Assert.IsTrue(renamedPath.Contains("/" + renamedChildName, StringComparison.Ordinal));

        JObject getResponse = await SendToolCallAsync("get_gameobject", new JObject
        {
            ["targetPath"] = renamedPath
        });
        JObject got = GetStructuredContent(getResponse);
        Assert.AreEqual(renamedChildName, got.Value<string>("name"));

        JObject deleteChildResponse = await SendToolCallAsync("delete_gameobject", new JObject
        {
            ["targetPath"] = renamedPath,
            ["timeoutMs"] = 30000
        });
        JObject deleteChild = GetStructuredContent(deleteChildResponse);
        Assert.AreEqual(true, deleteChild.Value<bool>("deleted"));

        JObject deleteParentResponse = await SendToolCallAsync("delete_gameobject", new JObject
        {
            ["targetPath"] = parentPath,
            ["timeoutMs"] = 30000
        });
        JObject deleteParent = GetStructuredContent(deleteParentResponse);
        Assert.AreEqual(true, deleteParent.Value<bool>("deleted"));
    }

    [Test]
    public async Task SceneUiAndPrefabInstanceMutations_WorkViaToolsCall()
    {
        string suffix = Guid.NewGuid().ToString("N");
        string uiRootName = "__Phase9UiRoot_" + suffix;
        string uiChildName = "__Phase9UiChild_" + suffix;
        string plainName = "__Phase9Plain_" + suffix;
        string prefabRootName = "__Phase9PrefabRoot_" + suffix;
        string prefabChildName = "__Phase9PrefabChild_" + suffix;
        string instanceName = "__Phase9PrefabInstance_" + suffix;
        string externalName = "__Phase9External_" + suffix;

        string uiRootPath = string.Empty;
        string plainPath = string.Empty;
        string prefabRootPath = string.Empty;
        string instancePath = string.Empty;
        string externalPath = string.Empty;

        CreateTempTestPrefab();

        try
        {
            JObject uiRootCreateResponse = await SendToolCallAsync("create_gameobject", new JObject
            {
                ["name"] = uiRootName,
                ["primitiveType"] = "UIEmpty",
                ["timeoutMs"] = 30000
            });
            JObject uiRootCreated = GetStructuredContent(uiRootCreateResponse);
            uiRootPath = uiRootCreated.Value<string>("createdPath");
            Assert.IsFalse(string.IsNullOrWhiteSpace(uiRootPath));

            JObject uiChildCreateResponse = await SendToolCallAsync("create_gameobject", new JObject
            {
                ["name"] = uiChildName,
                ["parentPath"] = uiRootPath,
                ["timeoutMs"] = 30000
            });
            JObject uiChildCreated = GetStructuredContent(uiChildCreateResponse);
            string uiChildPath = uiChildCreated.Value<string>("createdPath");
            Assert.IsFalse(string.IsNullOrWhiteSpace(uiChildPath));

            JObject uiChildInfoResponse = await SendToolCallAsync("get_gameobject", new JObject
            {
                ["targetPath"] = uiChildPath
            });
            JObject uiChildInfo = GetStructuredContent(uiChildInfoResponse);
            JArray uiChildComponents = uiChildInfo["components"] as JArray;
            Assert.IsNotNull(uiChildComponents);
            Assert.IsTrue(uiChildComponents.Any(c => string.Equals(c?.ToString(), "RectTransform", StringComparison.Ordinal)));

            JObject addImageResponse = await SendToolCallAsync("manage_component", new JObject
            {
                ["action"] = "add",
                ["targetPath"] = uiChildPath,
                ["componentType"] = "Image"
            });
            JObject addImage = GetStructuredContent(addImageResponse);
            Assert.AreEqual(true, addImage.Value<bool>("componentPresent"));

            JObject plainCreateResponse = await SendToolCallAsync("create_gameobject", new JObject
            {
                ["name"] = plainName,
                ["timeoutMs"] = 30000
            });
            JObject plainCreated = GetStructuredContent(plainCreateResponse);
            plainPath = plainCreated.Value<string>("createdPath");

            JObject invalidUiAddResponse = await SendToolCallAsync("manage_component", new JObject
            {
                ["action"] = "add",
                ["targetPath"] = plainPath,
                ["componentType"] = "Image"
            });
            Assert.AreEqual(true, invalidUiAddResponse["result"]?["isError"]?.Value<bool>());
            string invalidUiAddError = GetToolErrorText(invalidUiAddResponse);
            StringAssert.Contains("RectTransform", invalidUiAddError);

            JObject prefabRootCreateResponse = await SendToolCallAsync("create_gameobject", new JObject
            {
                ["name"] = prefabRootName,
                ["timeoutMs"] = 30000
            });
            JObject prefabRootCreated = GetStructuredContent(prefabRootCreateResponse);
            prefabRootPath = prefabRootCreated.Value<string>("createdPath");

            JObject prefabChildCreateResponse = await SendToolCallAsync("create_gameobject", new JObject
            {
                ["name"] = prefabChildName,
                ["parentPath"] = prefabRootPath,
                ["timeoutMs"] = 30000
            });
            JObject prefabChildCreated = GetStructuredContent(prefabChildCreateResponse);
            string prefabChildPath = prefabChildCreated.Value<string>("createdPath");
            Assert.IsFalse(string.IsNullOrWhiteSpace(prefabChildPath));

            JObject createPrefabResponse = await SendToolCallAsync("create_prefab", new JObject
            {
                ["targetPath"] = prefabRootPath,
                ["outputPath"] = tempPrefabPath,
                ["timeoutMs"] = 30000
            });
            JObject createdPrefab = GetStructuredContent(createPrefabResponse);
            tempPrefabCreatedByTest = createdPrefab.Value<bool>("created");
            Assert.IsFalse(string.IsNullOrWhiteSpace(createdPrefab.Value<string>("prefabPath")));

            JObject instantiateResponse = await SendToolCallAsync("instantiate_prefab_in_scene", new JObject
            {
                ["prefabPath"] = tempPrefabPath,
                ["name"] = instanceName,
                ["timeoutMs"] = 30000
            });
            JObject instantiated = GetStructuredContent(instantiateResponse);
            instancePath = instantiated.Value<string>("instancePath");
            Assert.IsFalse(string.IsNullOrWhiteSpace(instancePath));

            JObject externalCreateResponse = await SendToolCallAsync("create_gameobject", new JObject
            {
                ["name"] = externalName,
                ["timeoutMs"] = 30000
            });
            JObject externalCreated = GetStructuredContent(externalCreateResponse);
            externalPath = externalCreated.Value<string>("createdPath");
            Assert.IsFalse(string.IsNullOrWhiteSpace(externalPath));

            string instanceChildPath = instancePath + "/" + prefabChildName;
            JObject reparentIntoPrefabInstanceResponse = await SendToolCallAsync("parent_gameobject", new JObject
            {
                ["targetPath"] = externalPath,
                ["parentPath"] = instanceChildPath,
                ["worldSpace"] = false,
                ["timeoutMs"] = 30000
            });
            JObject reparented = GetStructuredContent(reparentIntoPrefabInstanceResponse);
            Assert.AreEqual(true, reparented.Value<bool>("reparented"));
            string reparentedPath = reparented.Value<string>("childPath");
            Assert.IsTrue(reparentedPath.StartsWith(instancePath + "/", StringComparison.Ordinal));
        }
        finally
        {
            if (!string.IsNullOrWhiteSpace(externalPath))
            {
                try
                {
                    await SendToolCallAsync("delete_gameobject", new JObject
                    {
                        ["targetPath"] = externalPath,
                        ["timeoutMs"] = 30000
                    });
                }
                catch
                {
                    // Cleanup best effort.
                }
            }

            if (!string.IsNullOrWhiteSpace(instancePath))
            {
                try
                {
                    await SendToolCallAsync("delete_gameobject", new JObject
                    {
                        ["targetPath"] = instancePath,
                        ["timeoutMs"] = 30000
                    });
                }
                catch
                {
                    // Cleanup best effort.
                }
            }

            if (!string.IsNullOrWhiteSpace(prefabRootPath))
            {
                try
                {
                    await SendToolCallAsync("delete_gameobject", new JObject
                    {
                        ["targetPath"] = prefabRootPath,
                        ["timeoutMs"] = 30000
                    });
                }
                catch
                {
                    // Cleanup best effort.
                }
            }

            if (!string.IsNullOrWhiteSpace(plainPath))
            {
                try
                {
                    await SendToolCallAsync("delete_gameobject", new JObject
                    {
                        ["targetPath"] = plainPath,
                        ["timeoutMs"] = 30000
                    });
                }
                catch
                {
                    // Cleanup best effort.
                }
            }

            if (!string.IsNullOrWhiteSpace(uiRootPath))
            {
                try
                {
                    await SendToolCallAsync("delete_gameobject", new JObject
                    {
                        ["targetPath"] = uiRootPath,
                        ["timeoutMs"] = 30000
                    });
                }
                catch
                {
                    // Cleanup best effort.
                }
            }

            EnsureTempPrefabDeleted();
        }
    }

    [Test]
    public async Task SceneListInstantiateLayerTag_WorksViaToolsCall()
    {
        CreateTempTestPrefab();

        string suffix = Guid.NewGuid().ToString("N");
        string instanceName = "__Phase9Instance_" + suffix;
        string instancePath = string.Empty;

        JObject instantiateResponse = await SendToolCallAsync("instantiate_prefab_in_scene", new JObject
        {
            ["prefabPath"] = tempPrefabPath,
            ["name"] = instanceName,
            ["timeoutMs"] = 30000
        });
        JObject instantiate = GetStructuredContent(instantiateResponse);
        Assert.AreEqual(true, instantiate.Value<bool>("instantiated"));
        instancePath = instantiate.Value<string>("instancePath");
        Assert.IsFalse(string.IsNullOrWhiteSpace(instancePath));

        JObject setLayerResponse = await SendToolCallAsync("set_layer", new JObject
        {
            ["targetPath"] = instancePath,
            ["layer"] = "Default",
            ["timeoutMs"] = 30000
        });
        JObject setLayer = GetStructuredContent(setLayerResponse);
        Assert.AreEqual(true, setLayer.Value<bool>("updated"));
        Assert.AreEqual(0, setLayer.Value<int>("layer"));

        JObject setTagResponse = await SendToolCallAsync("set_tag", new JObject
        {
            ["targetPath"] = instancePath,
            ["tagName"] = "Untagged",
            ["timeoutMs"] = 30000
        });
        JObject setTag = GetStructuredContent(setTagResponse);
        Assert.AreEqual(true, setTag.Value<bool>("updated"));
        Assert.AreEqual("Untagged", setTag.Value<string>("tagName"));

        JObject getResponse = await SendToolCallAsync("get_gameobject", new JObject
        {
            ["targetPath"] = instancePath
        });
        JObject got = GetStructuredContent(getResponse);
        Assert.AreEqual("Untagged", got.Value<string>("tag"));
        Assert.AreEqual(0, got.Value<int>("layer"));

        JObject listPathsResponse = await SendToolCallAsync("list_gameobjects", new JObject
        {
            ["mode"] = "paths",
            ["searchTerm"] = instanceName,
            ["includeInactive"] = true,
            ["pageSize"] = 100
        });
        JObject listPaths = GetStructuredContent(listPathsResponse);
        JArray paths = listPaths["paths"] as JArray;
        Assert.IsNotNull(paths);
        Assert.IsTrue(paths.Any(p => string.Equals(p?.ToString(), instancePath, StringComparison.OrdinalIgnoreCase)));

        JObject listDetailedResponse = await SendToolCallAsync("list_gameobjects", new JObject
        {
            ["mode"] = "detailed",
            ["searchTerm"] = instanceName,
            ["includeInactive"] = true,
            ["pageSize"] = 100
        });
        JObject listDetailed = GetStructuredContent(listDetailedResponse);
        JArray entries = listDetailed["entries"] as JArray;
        Assert.IsNotNull(entries);
        Assert.IsTrue(entries.Any(e => string.Equals(e?["name"]?.ToString(), instanceName, StringComparison.Ordinal)));

        JObject deleteResponse = await SendToolCallAsync("delete_gameobject", new JObject
        {
            ["targetPath"] = instancePath,
            ["timeoutMs"] = 30000
        });
        JObject deleted = GetStructuredContent(deleteResponse);
        Assert.AreEqual(true, deleted.Value<bool>("deleted"));
    }

    [Test]
    public async Task IterationAndPrefabAssetCommands_WorksViaToolsCall()
    {
        string suffix = Guid.NewGuid().ToString("N");
        string sourceName = "__Phase9PrefabSource_" + suffix;
        string sourcePath = string.Empty;
        string prefabPath = $"{TempSceneFolder}/__Prefab_{suffix}.prefab";
        string variantPath = $"{TempSceneFolder}/__PrefabVariant_{suffix}.prefab";
        string capturePath = $"Logs/UnityMcpCaptures/__Phase9Capture_{suffix}.png";
        string absoluteCapturePath = Path.GetFullPath(capturePath);
        bool initialPaused = EditorApplication.isPaused;
        bool prefabCreatedByTest = false;
        bool variantCreatedByTest = false;
        bool captureCreatedByTest = false;

        Assert.IsNull(AssetDatabase.LoadAssetAtPath<UnityEngine.Object>(prefabPath));
        Assert.IsNull(AssetDatabase.LoadAssetAtPath<UnityEngine.Object>(variantPath));
        Assert.IsFalse(File.Exists(absoluteCapturePath));

        try
        {
            JObject createSourceResponse = await SendToolCallAsync("create_gameobject", new JObject
            {
                ["name"] = sourceName,
                ["timeoutMs"] = 30000
            });
            JObject createSource = GetStructuredContent(createSourceResponse);
            Assert.AreEqual(true, createSource.Value<bool>("created"));
            sourcePath = createSource.Value<string>("createdPath");
            Assert.IsFalse(string.IsNullOrWhiteSpace(sourcePath));

            JObject createPrefabResponse = await SendToolCallAsync("create_prefab", new JObject
            {
                ["targetPath"] = sourcePath,
                ["outputPath"] = prefabPath,
                ["timeoutMs"] = 30000
            });
            JObject createdPrefab = GetStructuredContent(createPrefabResponse);
            prefabCreatedByTest = createdPrefab.Value<bool>("created");
            Assert.AreEqual(true, createdPrefab.Value<bool>("created"));
            Assert.AreEqual(prefabPath, createdPrefab.Value<string>("prefabPath"));
            Assert.IsNotNull(AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath));

            JObject createVariantResponse = await SendToolCallAsync("create_prefab_variant", new JObject
            {
                ["prefabPath"] = prefabPath,
                ["outputPath"] = variantPath,
                ["timeoutMs"] = 30000
            });
            JObject createdVariant = GetStructuredContent(createVariantResponse);
            variantCreatedByTest = createdVariant.Value<bool>("created");
            Assert.AreEqual(true, createdVariant.Value<bool>("created"));
            Assert.AreEqual(variantPath, createdVariant.Value<string>("variantPrefabPath"));
            GameObject variantAsset = AssetDatabase.LoadAssetAtPath<GameObject>(variantPath);
            Assert.IsNotNull(variantAsset);
            Assert.AreEqual(PrefabAssetType.Variant, PrefabUtility.GetPrefabAssetType(variantAsset));

            JObject pauseResponse = await SendToolCallAsync("play_pause", new JObject
            {
                ["mode"] = initialPaused ? "resume" : "pause"
            });
            JObject pause = GetStructuredContent(pauseResponse);
            Assert.IsNotNull(pause["isPaused"]);

            JObject restorePauseResponse = await SendToolCallAsync("play_pause", new JObject
            {
                ["mode"] = initialPaused ? "pause" : "resume"
            });
            JObject restored = GetStructuredContent(restorePauseResponse);
            Assert.AreEqual(initialPaused, restored.Value<bool>("isPaused"));

            JObject stepResponse = await SendToolCallAsync("play_step", new JObject());
            JObject step = GetStructuredContent(stepResponse);
            Assert.IsNotNull(step["stepped"]);

            JObject captureResponse = await SendToolCallAsync("capture_game_view", new JObject
            {
                ["outputPath"] = capturePath,
                ["superSize"] = 1,
                ["timeoutMs"] = 30000
            });
            JObject capture = GetStructuredContent(captureResponse);
            captureCreatedByTest = capture.Value<bool>("captured") && File.Exists(absoluteCapturePath);
            Assert.AreEqual(true, capture.Value<bool>("captured"));
            Assert.IsFalse(string.IsNullOrWhiteSpace(capture.Value<string>("outputPath")));
            Assert.IsFalse(string.IsNullOrWhiteSpace(capture.Value<string>("absolutePath")));
        }
        finally
        {
            EditorApplication.isPaused = initialPaused;

            if (captureCreatedByTest && File.Exists(absoluteCapturePath))
            {
                File.Delete(absoluteCapturePath);
            }

            if (!string.IsNullOrWhiteSpace(sourcePath))
            {
                try
                {
                    await SendToolCallAsync("delete_gameobject", new JObject
                    {
                        ["targetPath"] = sourcePath,
                        ["timeoutMs"] = 30000
                    });
                }
                catch
                {
                    // Cleanup best effort.
                }
            }

            if (variantCreatedByTest)
            {
                AssetDatabase.DeleteAsset(variantPath);
            }

            if (prefabCreatedByTest)
            {
                AssetDatabase.DeleteAsset(prefabPath);
            }

            AssetDatabase.Refresh();
        }
    }

    [Test]
    public async Task GameObjectFullAndAssetReferences_WorksViaToolsCall()
    {
        string suffix = Guid.NewGuid().ToString("N");
        string objectName = "__Phase9Full_" + suffix;
        string objectPath = string.Empty;
        string variantPath = $"{TempSceneFolder}/__ReferenceVariant_{suffix}.prefab";
        bool variantCreatedByTest = false;

        Assert.IsNull(AssetDatabase.LoadAssetAtPath<UnityEngine.Object>(variantPath));

        CreateTempTestPrefab();

        try
        {
            JObject createResponse = await SendToolCallAsync("create_gameobject", new JObject
            {
                ["name"] = objectName,
                ["timeoutMs"] = 30000
            });
            JObject created = GetStructuredContent(createResponse);
            Assert.AreEqual(true, created.Value<bool>("created"));
            objectPath = created.Value<string>("createdPath");
            Assert.IsFalse(string.IsNullOrWhiteSpace(objectPath));

            JObject fullResponse = await SendToolCallAsync("get_gameobject_full", new JObject
            {
                ["targetPath"] = objectPath,
                ["includeInactive"] = true
            });
            JObject full = GetStructuredContent(fullResponse);
            JObject summary = full["summary"] as JObject;
            Assert.IsNotNull(summary);
            Assert.AreEqual(objectName, summary.Value<string>("name"));
            JArray componentSnapshots = full["componentSnapshots"] as JArray;
            Assert.IsNotNull(componentSnapshots);
            Assert.IsTrue(componentSnapshots.Count > 0);
            Assert.IsTrue(componentSnapshots.Any(c => string.Equals(c?["componentType"]?.ToString(), "Transform", StringComparison.Ordinal)));

            JObject variantResponse = await SendToolCallAsync("create_prefab_variant", new JObject
            {
                ["prefabPath"] = tempPrefabPath,
                ["outputPath"] = variantPath,
                ["timeoutMs"] = 30000
            });
            JObject variant = GetStructuredContent(variantResponse);
            variantCreatedByTest = variant.Value<bool>("created");
            Assert.AreEqual(true, variant.Value<bool>("created"));
            Assert.IsNotNull(AssetDatabase.LoadAssetAtPath<GameObject>(variantPath));

            JObject referencesResponse = await SendToolCallAsync("find_asset_references", new JObject
            {
                ["assetPath"] = tempPrefabPath,
                ["mode"] = "referencers",
                ["recursive"] = false,
                ["includePackages"] = false,
                ["maxCount"] = 1000,
                ["timeoutMs"] = 120000
            });
            JObject references = GetStructuredContent(referencesResponse);
            JArray referencers = references["referencers"] as JArray;
            Assert.IsNotNull(referencers);
            Assert.IsTrue(referencers.Any(r => string.Equals(r?.ToString(), variantPath, StringComparison.OrdinalIgnoreCase)));
        }
        finally
        {
            if (!string.IsNullOrWhiteSpace(objectPath))
            {
                try
                {
                    await SendToolCallAsync("delete_gameobject", new JObject
                    {
                        ["targetPath"] = objectPath,
                        ["timeoutMs"] = 30000
                    });
                }
                catch
                {
                    // Cleanup best effort.
                }
            }

            if (variantCreatedByTest)
            {
                AssetDatabase.DeleteAsset(variantPath);
            }

            AssetDatabase.Refresh();
        }
    }

    [Test]
    public async Task NetCommands_StatusAndDryRun_WorksViaToolsCall()
    {
        JObject statusResponse = await SendToolCallAsync("net_status", new JObject());
        JObject status = GetStructuredContent(statusResponse);
        Assert.IsNotNull(status["hasNetworkManager"]);
        Assert.IsNotNull(status["isListening"]);

        JObject spawnedResponse = await SendToolCallAsync("net_list_spawned_objects", new JObject
        {
            ["maxCount"] = 32
        });
        JObject spawned = GetStructuredContent(spawnedResponse);
        Assert.IsNotNull(spawned["totalCount"]);
        Assert.IsNotNull(spawned["entries"]);

        JObject metricsResponse = await SendToolCallAsync("net_metrics_snapshot", new JObject());
        JObject metrics = GetStructuredContent(metricsResponse);
        Assert.IsNotNull(metrics["rttToServerMs"]);
        Assert.IsNotNull(metrics["perClientRtt"]);

        JObject dryStartHostResponse = await SendToolCallAsync("net_start_host", new JObject
        {
            ["dryRun"] = true
        });
        JObject dryStartHost = GetStructuredContent(dryStartHostResponse);
        Assert.AreEqual(true, dryStartHost.Value<bool>("dryRun"));
        Assert.AreEqual("net_start_host", dryStartHost.Value<string>("command"));

        JObject dryStartClientResponse = await SendToolCallAsync("net_start_client", new JObject
        {
            ["joinCode"] = "ABC123",
            ["dryRun"] = true
        });
        JObject dryStartClient = GetStructuredContent(dryStartClientResponse);
        Assert.AreEqual(true, dryStartClient.Value<bool>("dryRun"));
        Assert.AreEqual("net_start_client", dryStartClient.Value<string>("command"));

        JObject dryShutdownResponse = await SendToolCallAsync("net_shutdown", new JObject
        {
            ["dryRun"] = true
        });
        JObject dryShutdown = GetStructuredContent(dryShutdownResponse);
        Assert.AreEqual(true, dryShutdown.Value<bool>("dryRun"));
        Assert.AreEqual("net_shutdown", dryShutdown.Value<string>("command"));
    }

    [Test]
    public async Task PerformanceDiagnosticsCommands_WorksViaToolsCall()
    {
        string captureId = string.Empty;
        bool captureActive = false;
        string tempSnapshotPath = Path.Combine("Logs", $"__UnityMcpPhase10_Memory_{Guid.NewGuid():N}.json");
        string absoluteTempSnapshotPath = Path.GetFullPath(tempSnapshotPath);

        try
        {
            JObject startResponse = await SendToolCallAsync("profiler_capture_start", new JObject
            {
                ["maxCount"] = 512,
                ["timeoutMs"] = 30000
            });
            JObject start = GetStructuredContent(startResponse);
            Assert.AreEqual(true, start.Value<bool>("started"));
            captureId = start.Value<string>("captureId");
            Assert.IsFalse(string.IsNullOrWhiteSpace(captureId));
            captureActive = true;

            await Task.Delay(250);

            JObject stopResponse = await SendToolCallAsync("profiler_capture_stop", new JObject
            {
                ["timeoutMs"] = 30000
            });
            JObject stop = GetStructuredContent(stopResponse);
            Assert.AreEqual(true, stop.Value<bool>("stopped"));
            Assert.AreEqual(captureId, stop.Value<string>("captureId"));
            captureActive = false;

            JObject cpuResponse = await SendToolCallAsync("profiler_worst_cpu_frames", new JObject
            {
                ["captureId"] = captureId,
                ["count"] = 5
            });
            JObject cpu = GetStructuredContent(cpuResponse);
            Assert.AreEqual("cpu", cpu.Value<string>("metric"));
            Assert.IsNotNull(cpu["frames"]);
            Assert.GreaterOrEqual(cpu.Value<int>("returnedCount"), 1);

            JObject gcResponse = await SendToolCallAsync("profiler_worst_gc_frames", new JObject
            {
                ["captureId"] = captureId,
                ["count"] = 5
            });
            JObject gc = GetStructuredContent(gcResponse);
            Assert.AreEqual("gc", gc.Value<string>("metric"));
            Assert.IsNotNull(gc["frames"]);

            JObject snapshotOneResponse = await SendToolCallAsync("memory_snapshot", new JObject
            {
                ["name"] = "phase10_base",
                ["outputPath"] = tempSnapshotPath
            });
            JObject snapshotOne = GetStructuredContent(snapshotOneResponse);
            Assert.IsFalse(string.IsNullOrWhiteSpace(snapshotOne.Value<string>("snapshotId")));
            Assert.IsFalse(string.IsNullOrWhiteSpace(snapshotOne.Value<string>("outputPath")));
            Assert.IsTrue(File.Exists(absoluteTempSnapshotPath));

            await Task.Delay(25);

            JObject snapshotTwoResponse = await SendToolCallAsync("memory_snapshot", new JObject
            {
                ["name"] = "phase10_target"
            });
            JObject snapshotTwo = GetStructuredContent(snapshotTwoResponse);
            Assert.IsFalse(string.IsNullOrWhiteSpace(snapshotTwo.Value<string>("snapshotId")));

            JObject diffResponse = await SendToolCallAsync("memory_diff", new JObject
            {
                ["baseSnapshotId"] = snapshotOne.Value<string>("snapshotId"),
                ["targetSnapshotId"] = snapshotTwo.Value<string>("snapshotId")
            });
            JObject diff = GetStructuredContent(diffResponse);
            Assert.AreEqual(snapshotOne.Value<string>("snapshotId"), diff.Value<string>("baseSnapshotId"));
            Assert.AreEqual(snapshotTwo.Value<string>("snapshotId"), diff.Value<string>("targetSnapshotId"));
            Assert.IsNotNull(diff["deltaGcTotalMemoryBytes"]);
        }
        finally
        {
            if (captureActive)
            {
                try
                {
                    await SendToolCallAsync("profiler_capture_stop", new JObject
                    {
                        ["timeoutMs"] = 30000
                    });
                }
                catch
                {
                    // Cleanup best effort.
                }
            }

            if (File.Exists(absoluteTempSnapshotPath))
            {
                File.Delete(absoluteTempSnapshotPath);
            }
        }
    }

    [Test]
    public async Task Phase12_SceneAssetsSelectionCommands_WorkViaToolsCall()
    {
        string suffix = Guid.NewGuid().ToString("N");
        string folderName = $"__UnityMcpPhase12_{suffix}";
        string folderPath = $"Assets/{folderName}";
        string copiedPath = $"{folderPath}/Copied.prefab";
        string movedPath = $"{folderPath}/Moved.prefab";
        string objectName = $"__UnityMcpPhase12Obj_{suffix}";
        string objectPath = string.Empty;
        bool folderCreatedByTest = false;
        bool copiedAssetCreatedByTest = false;
        bool movedAssetCreatedByTest = false;

        Assert.IsFalse(AssetDatabase.IsValidFolder(folderPath));
        Assert.IsNull(AssetDatabase.LoadAssetAtPath<UnityEngine.Object>(copiedPath));
        Assert.IsNull(AssetDatabase.LoadAssetAtPath<UnityEngine.Object>(movedPath));

        CreateTempTestPrefab();

        try
        {
            JObject listOpenedResponse = await SendToolCallAsync("scene_list_opened", new JObject());
            JObject listOpened = GetStructuredContent(listOpenedResponse);
            Assert.GreaterOrEqual(listOpened.Value<int>("openedSceneCount"), 1);
            string activeScenePath = listOpened.Value<string>("activeScenePath");
            string activeSceneName = listOpened.Value<string>("activeSceneName");
            string activeSceneRef = string.IsNullOrWhiteSpace(activeScenePath) ? activeSceneName : activeScenePath;
            if (string.IsNullOrWhiteSpace(activeSceneRef))
            {
                UnityEngine.SceneManagement.Scene activeScene = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
                activeScenePath = activeScene.path ?? string.Empty;
                activeSceneName = activeScene.name ?? string.Empty;
                activeSceneRef = string.IsNullOrWhiteSpace(activeScenePath) ? activeSceneName : activeScenePath;
            }

            if (string.IsNullOrWhiteSpace(activeSceneRef))
            {
                JArray openedScenes = listOpened["scenes"] as JArray;
                JObject firstScene = openedScenes?.FirstOrDefault() as JObject;
                activeScenePath = firstScene?["scenePath"]?.ToString() ?? string.Empty;
                activeSceneName = firstScene?["sceneName"]?.ToString() ?? string.Empty;
                activeSceneRef = string.IsNullOrWhiteSpace(activeScenePath) ? activeSceneName : activeScenePath;
            }

            if (!string.IsNullOrWhiteSpace(activeSceneRef))
            {
                JObject setActiveResponse = await SendToolCallAsync("scene_set_active", new JObject
                {
                    ["scenePath"] = activeSceneRef
                });
                JObject setActive = GetStructuredContent(setActiveResponse);
                Assert.IsNotNull(setActive["setActive"]);
                string setScenePath = setActive.Value<string>("scenePath");
                string setSceneName = setActive.Value<string>("sceneName");
                Assert.IsNotNull(setScenePath ?? setSceneName);

                JObject unloadResponse = await SendToolCallAsync("scene_unload", new JObject
                {
                    ["scenePath"] = activeSceneRef,
                    ["dryRun"] = true
                });
                JObject unloadDryRun = GetStructuredContent(unloadResponse);
                Assert.IsNotNull(unloadDryRun["dryRun"]);
                Assert.AreEqual("scene_unload", unloadDryRun.Value<string>("command"));
            }

            JObject createFolderResponse = await SendToolCallAsync("assets_create_folder", new JObject
            {
                ["parentPath"] = "Assets",
                ["name"] = folderName
            });
            JObject createFolder = GetStructuredContent(createFolderResponse);
            folderCreatedByTest = createFolder.Value<bool>("created");
            Assert.AreEqual(true, createFolder.Value<bool>("created"));
            Assert.AreEqual(folderPath, createFolder.Value<string>("folderPath"));

            JObject copyResponse = await SendToolCallAsync("assets_copy", new JObject
            {
                ["assetPath"] = tempPrefabPath,
                ["outputPath"] = copiedPath
            });
            JObject copied = GetStructuredContent(copyResponse);
            copiedAssetCreatedByTest = copied.Value<bool>("copied");
            Assert.AreEqual(true, copied.Value<bool>("copied"));

            JObject moveResponse = await SendToolCallAsync("assets_move", new JObject
            {
                ["assetPath"] = copiedPath,
                ["outputPath"] = movedPath
            });
            JObject moved = GetStructuredContent(moveResponse);
            movedAssetCreatedByTest = moved.Value<bool>("moved");
            if (movedAssetCreatedByTest)
            {
                copiedAssetCreatedByTest = false;
            }

            Assert.AreEqual(true, moved.Value<bool>("moved"));
            Assert.IsNotNull(AssetDatabase.LoadAssetAtPath<GameObject>(movedPath));

            JObject findResponse = await SendToolCallAsync("assets_find", new JObject
            {
                ["searchTerm"] = suffix,
                ["includePackages"] = false,
                ["maxCount"] = 100
            });
            JObject found = GetStructuredContent(findResponse);
            JArray foundPaths = found["assetPaths"] as JArray;
            Assert.IsNotNull(foundPaths);

            JObject createObjectResponse = await SendToolCallAsync("create_gameobject", new JObject
            {
                ["name"] = objectName,
                ["timeoutMs"] = 30000
            });
            JObject createdObject = GetStructuredContent(createObjectResponse);
            objectPath = createdObject.Value<string>("createdPath");
            Assert.IsFalse(string.IsNullOrWhiteSpace(objectPath));

            JObject setSelectionResponse = await SendToolCallAsync("editor_selection_set", new JObject
            {
                ["targetPath"] = objectPath,
                ["pathsCsv"] = movedPath
            });
            JObject setSelection = GetStructuredContent(setSelectionResponse);
            Assert.AreEqual(true, setSelection.Value<bool>("updated"));
            Assert.GreaterOrEqual(setSelection.Value<int>("resolvedCount"), 1);

            JObject getSelectionResponse = await SendToolCallAsync("editor_selection_get", new JObject());
            JObject selection = GetStructuredContent(getSelectionResponse);
            Assert.GreaterOrEqual(selection.Value<int>("selectionCount"), 1);
            JArray hierarchyPaths = selection["hierarchyPaths"] as JArray;
            JArray assetPaths = selection["assetPaths"] as JArray;
            Assert.IsNotNull(hierarchyPaths);
            Assert.IsNotNull(assetPaths);
        }
        finally
        {
            if (!string.IsNullOrWhiteSpace(objectPath))
            {
                try
                {
                    await SendToolCallAsync("delete_gameobject", new JObject
                    {
                        ["targetPath"] = objectPath,
                        ["timeoutMs"] = 30000
                    });
                }
                catch
                {
                    // Cleanup best effort.
                }
            }

            if (movedAssetCreatedByTest)
            {
                AssetDatabase.DeleteAsset(movedPath);
            }

            if (copiedAssetCreatedByTest)
            {
                AssetDatabase.DeleteAsset(copiedPath);
            }

            if (folderCreatedByTest &&
                AssetDatabase.IsValidFolder(folderPath) &&
                AssetDatabase.FindAssets(string.Empty, new[] { folderPath }).Length == 0)
            {
                AssetDatabase.DeleteAsset(folderPath);
            }

            AssetDatabase.Refresh();
        }
    }

    [Test]
    public async Task Phase13_ComponentAndDuplicateAndAssetData_WorkViaToolsCall()
    {
        string suffix = Guid.NewGuid().ToString("N");
        string sourceName = "__Phase13Source_" + suffix;
        string sourcePath = string.Empty;
        string duplicatePath = string.Empty;

        CreateTempTestPrefab();

        try
        {
            JObject listResponse = await SendToolCallAsync("component_list", new JObject
            {
                ["searchTerm"] = "Transform",
                ["maxCount"] = 100
            });
            JObject listed = GetStructuredContent(listResponse);
            JArray componentEntries = listed["entries"] as JArray;
            Assert.IsNotNull(componentEntries);
            Assert.IsTrue(componentEntries.Any(e => string.Equals(e?["name"]?.ToString(), "Transform", StringComparison.Ordinal)));

            JObject createSourceResponse = await SendToolCallAsync("create_gameobject", new JObject
            {
                ["name"] = sourceName,
                ["timeoutMs"] = 30000
            });
            JObject createSource = GetStructuredContent(createSourceResponse);
            sourcePath = createSource.Value<string>("createdPath");
            Assert.IsFalse(string.IsNullOrWhiteSpace(sourcePath));

            JObject duplicateResponse = await SendToolCallAsync("gameobject_duplicate", new JObject
            {
                ["targetPath"] = sourcePath,
                ["name"] = sourceName + "_Copy",
                ["timeoutMs"] = 30000
            });
            JObject duplicated = GetStructuredContent(duplicateResponse);
            Assert.AreEqual(true, duplicated.Value<bool>("duplicated"));
            duplicatePath = duplicated.Value<string>("duplicatePath");
            Assert.IsFalse(string.IsNullOrWhiteSpace(duplicatePath));

            JObject componentGetResponse = await SendToolCallAsync("component_get", new JObject
            {
                ["targetPath"] = duplicatePath,
                ["componentType"] = "Transform"
            });
            JObject componentData = GetStructuredContent(componentGetResponse);
            Assert.AreEqual("Transform", componentData.Value<string>("componentType"));
            Assert.Greater(componentData.Value<int>("propertyCount"), 0);

            JObject assetDataResponse = await SendToolCallAsync("assets_get_data", new JObject
            {
                ["assetPath"] = tempPrefabPath,
                ["includeDependencies"] = true
            });
            JObject assetData = GetStructuredContent(assetDataResponse);
            Assert.AreEqual(tempPrefabPath, assetData.Value<string>("assetPath"));
            Assert.AreEqual(true, assetData.Value<bool>("exists"));
            Assert.IsNotNull(assetData["guid"]);
            Assert.IsNotNull(assetData["dependencies"]);
        }
        finally
        {
            if (!string.IsNullOrWhiteSpace(duplicatePath))
            {
                try
                {
                    await SendToolCallAsync("delete_gameobject", new JObject
                    {
                        ["targetPath"] = duplicatePath,
                        ["timeoutMs"] = 30000
                    });
                }
                catch
                {
                    // Cleanup best effort.
                }
            }

            if (!string.IsNullOrWhiteSpace(sourcePath))
            {
                try
                {
                    await SendToolCallAsync("delete_gameobject", new JObject
                    {
                        ["targetPath"] = sourcePath,
                        ["timeoutMs"] = 30000
                    });
                }
                catch
                {
                    // Cleanup best effort.
                }
            }
        }
    }

    [Test]
    public async Task Phase14_SceneCreateAndGetData_WorkViaToolsCall()
    {
        string suffix = Guid.NewGuid().ToString("N");
        string scenePath = $"Assets/__UnityMcpPhase14_{suffix}.unity";
        string originalScenePath = UnityEngine.SceneManagement.SceneManager.GetActiveScene().path;
        string fallbackScenePath = ResolveAnySavedScenePath();
        bool sceneCreatedByTest = false;

        Assert.IsNull(AssetDatabase.LoadAssetAtPath<SceneAsset>(scenePath));

        try
        {
            if (string.IsNullOrWhiteSpace(UnityEngine.SceneManagement.SceneManager.GetActiveScene().path) &&
                !string.IsNullOrWhiteSpace(fallbackScenePath))
            {
                await SendToolCallAsync("scene_load", new JObject
                {
                    ["scenePath"] = fallbackScenePath
                });
            }

            JObject createResponse = await SendToolCallAsync("scene_create", new JObject
            {
                ["scenePath"] = scenePath
            });
            JObject created = GetStructuredContent(createResponse);
            sceneCreatedByTest = created.Value<bool>("created");
            Assert.AreEqual(true, created.Value<bool>("created"));
            Assert.AreEqual(scenePath, created.Value<string>("scenePath"));

            JObject loadResponse = await SendToolCallAsync("scene_load", new JObject
            {
                ["scenePath"] = scenePath
            });
            JObject loaded = GetStructuredContent(loadResponse);
            Assert.AreEqual(true, loaded.Value<bool>("loaded"));

            JObject getDataResponse = await SendToolCallAsync("scene_get_data", new JObject
            {
                ["scenePath"] = scenePath
            });
            JObject data = GetStructuredContent(getDataResponse);
            Assert.AreEqual(scenePath, data.Value<string>("scenePath"));
            Assert.IsNotNull(data["rootObjectPaths"]);
            Assert.GreaterOrEqual(data.Value<int>("rootObjectCount"), 0);
        }
        finally
        {
            if (!string.IsNullOrWhiteSpace(originalScenePath))
            {
                try
                {
                    await SendToolCallAsync("scene_load", new JObject
                    {
                        ["scenePath"] = originalScenePath
                    });
                }
                catch
                {
                    // Cleanup best effort.
                }
            }

            if (sceneCreatedByTest)
            {
                Scene loadedCreatedScene = SceneManager.GetSceneByPath(scenePath);
                if (loadedCreatedScene.IsValid() &&
                    loadedCreatedScene.isLoaded &&
                    !string.IsNullOrWhiteSpace(originalScenePath))
                {
                    EditorSceneManager.OpenScene(originalScenePath, OpenSceneMode.Single);
                }

                loadedCreatedScene = SceneManager.GetSceneByPath(scenePath);
                if (!loadedCreatedScene.IsValid() || !loadedCreatedScene.isLoaded)
                {
                    AssetDatabase.DeleteAsset(scenePath);
                }
            }

            AssetDatabase.Refresh();
        }
    }

    [Test]
    public async Task Phase15_AssetsUtilitiesAndValidation_WorkViaToolsCall()
    {
        string suffix = Guid.NewGuid().ToString("N");
        string textAssetPath = $"Assets/__UnityMcpPhase15_{suffix}.txt";
        string materialPath = $"Assets/__UnityMcpPhase15_{suffix}.mat";
        bool textAssetCreatedByTest = false;
        bool materialCreatedByTest = false;

        Assert.IsNull(AssetDatabase.LoadAssetAtPath<UnityEngine.Object>(textAssetPath));
        Assert.IsNull(AssetDatabase.LoadAssetAtPath<UnityEngine.Object>(materialPath));

        try
        {
            JObject shaderListResponse = await SendToolCallAsync("assets_shader_list_all", new JObject
            {
                ["maxCount"] = 200
            });
            JObject shaderList = GetStructuredContent(shaderListResponse);
            JArray shaderNames = shaderList["shaderNames"] as JArray;
            Assert.IsNotNull(shaderNames);
            Assert.Greater(shaderNames.Count, 0);
            string shaderName = shaderNames[0]?.ToString();
            Assert.IsFalse(string.IsNullOrWhiteSpace(shaderName));

            JObject createAssetResponse = await SendToolCallAsync("assets_create", new JObject
            {
                ["assetPath"] = textAssetPath,
                ["content"] = "phase15-test-content",
                ["overwrite"] = false
            });
            JObject createdAsset = GetStructuredContent(createAssetResponse);
            textAssetCreatedByTest = createdAsset.Value<bool>("created");
            Assert.AreEqual(true, createdAsset.Value<bool>("created"));
            Assert.AreEqual(textAssetPath, createdAsset.Value<string>("assetPath"));

            JObject createMaterialResponse = await SendToolCallAsync("assets_material_create", new JObject
            {
                ["outputPath"] = materialPath,
                ["shaderName"] = shaderName
            });
            JObject createdMaterial = GetStructuredContent(createMaterialResponse);
            materialCreatedByTest = createdMaterial.Value<bool>("created");
            Assert.AreEqual(true, createdMaterial.Value<bool>("created"));
            Assert.AreEqual(materialPath, createdMaterial.Value<string>("materialPath"));
            Assert.AreEqual(shaderName, createdMaterial.Value<string>("shaderName"));

            JObject tagsLayersResponse = await SendToolCallAsync("tags_layers_list", new JObject());
            JObject tagsLayers = GetStructuredContent(tagsLayersResponse);
            Assert.IsNotNull(tagsLayers["tags"]);
            Assert.IsNotNull(tagsLayers["layers"]);
            Assert.GreaterOrEqual(tagsLayers.Value<int>("layersCount"), 1);

            JObject validateSceneResponse = await SendToolCallAsync("scene_validate", new JObject());
            JObject sceneValidation = GetStructuredContent(validateSceneResponse);
            Assert.IsFalse(string.IsNullOrWhiteSpace(sceneValidation.Value<string>("sceneName")));
            Assert.AreEqual(true, sceneValidation.Value<bool>("isLoaded"));
            Assert.IsNotNull(sceneValidation["warnings"]);
        }
        finally
        {
            if (textAssetCreatedByTest)
            {
                AssetDatabase.DeleteAsset(textAssetPath);
            }

            if (materialCreatedByTest)
            {
                AssetDatabase.DeleteAsset(materialPath);
            }

            AssetDatabase.Refresh();
        }
    }

    private static string ResolveAnySavedScenePath()
    {
        UnityEditor.EditorBuildSettingsScene[] buildScenes = UnityEditor.EditorBuildSettings.scenes;
        for (int i = 0; i < buildScenes.Length; i++)
        {
            UnityEditor.EditorBuildSettingsScene candidate = buildScenes[i];
            if (candidate != null && candidate.enabled && !string.IsNullOrWhiteSpace(candidate.path))
            {
                return candidate.path;
            }
        }

        string[] allSceneGuids = AssetDatabase.FindAssets("t:Scene", new[] { "Assets" });
        for (int i = 0; i < allSceneGuids.Length; i++)
        {
            string candidatePath = AssetDatabase.GUIDToAssetPath(allSceneGuids[i]);
            if (!string.IsNullOrWhiteSpace(candidatePath))
            {
                return candidatePath;
            }
        }

        return string.Empty;
    }

    [Test]
    public async Task MutationPolicy_ReadOnlyAndConfirmWrite_GatesMutations()
    {
        (bool hadPolicy, string policy, bool hadAllowlist, string allowlist) original = CaptureMutationPolicyState();
        try
        {
            UnityMCPServer.ClearConfirmWriteAllowlist();
            UnityMCPServer.SetMutationPolicyReadOnly();

            JObject readOnlyResponse = await SendToolCallAsync("refresh", new JObject());
            Assert.AreEqual(true, readOnlyResponse["result"]?["isError"]?.Value<bool>());
            StringAssert.Contains("[read_only]", GetToolErrorText(readOnlyResponse));

            UnityMCPServer.SetMutationPolicyConfirmWrite();

            JObject needsConfirmationResponse = await SendToolCallAsync("refresh", new JObject());
            Assert.AreEqual(true, needsConfirmationResponse["result"]?["isError"]?.Value<bool>());
            StringAssert.Contains("[needs_confirmation]", GetToolErrorText(needsConfirmationResponse));

            JObject confirmedResponse = await SendToolCallAsync("refresh", new JObject
            {
                ["confirmWrite"] = true
            });
            JObject confirmed = GetStructuredContent(confirmedResponse);
            Assert.AreEqual(true, confirmed.Value<bool>("refreshTriggered"));
        }
        finally
        {
            RestoreMutationPolicyState(original);
        }
    }

    [Test]
    public async Task IdempotencyKey_Conflict_IsReturnedForDifferentCommands()
    {
        string idempotencyKey = "phase11-idempotency-" + Guid.NewGuid().ToString("N");

        JObject firstResponse = await SendToolCallAsync("ping", new JObject
        {
            ["idempotencyKey"] = idempotencyKey
        });
        JObject first = GetStructuredContent(firstResponse);
        Assert.AreEqual("pong", first.Value<string>("message"));

        JObject conflictResponse = await SendToolCallAsync("get_editor_state", new JObject
        {
            ["idempotencyKey"] = idempotencyKey
        });
        Assert.AreEqual(true, conflictResponse["result"]?["isError"]?.Value<bool>());
        StringAssert.Contains("[conflict]", GetToolErrorText(conflictResponse));
    }

    [Test]
    public async Task TestAndBuildAutomation_DryRunAndStatus_WorksViaToolsCall()
    {
        JObject filteredDryRunResponse = await SendToolCallAsync("run_tests_filtered", new JObject
        {
            ["mode"] = "EditMode",
            ["assemblyNames"] = "Assembly-CSharp-Editor",
            ["dryRun"] = true
        });
        JObject filteredDryRun = GetStructuredContent(filteredDryRunResponse);
        Assert.AreEqual(true, filteredDryRun.Value<bool>("dryRun"));
        Assert.AreEqual("run_tests_filtered", filteredDryRun.Value<string>("command"));
        StringAssert.Contains("includePerformanceTests=false", filteredDryRun.Value<string>("plannedOperation"));

        JObject runTestsDryRunResponse = await SendToolCallAsync("run_tests", new JObject
        {
            ["mode"] = "EditMode",
            ["includePerformanceTests"] = true,
            ["dryRun"] = true
        });
        JObject runTestsDryRun = GetStructuredContent(runTestsDryRunResponse);
        Assert.AreEqual(true, runTestsDryRun.Value<bool>("dryRun"));
        Assert.AreEqual("run_tests", runTestsDryRun.Value<string>("command"));
        StringAssert.Contains("includePerformanceTests=true", runTestsDryRun.Value<string>("plannedOperation"));

        JObject buildStatusResponse = await SendToolCallAsync("build_status", new JObject());
        JObject buildStatus = GetStructuredContent(buildStatusResponse);
        Assert.IsNotNull(buildStatus["isBuildingPlayer"]);
        Assert.IsNotNull(buildStatus["hasLastBuild"]);

        JObject buildDryRunResponse = await SendToolCallAsync("build_player", new JObject
        {
            ["buildTarget"] = "StandaloneWindows64",
            ["outputPath"] = "Builds/UnityMcpDry/IntegrationDry.exe",
            ["developmentBuild"] = true,
            ["cleanBuild"] = true,
            ["dryRun"] = true
        });
        JObject buildDryRun = GetStructuredContent(buildDryRunResponse);
        Assert.AreEqual(true, buildDryRun.Value<bool>("dryRun"));
        Assert.AreEqual("build_player", buildDryRun.Value<string>("command"));

        string tempResultsPath = Path.Combine(
            "Logs",
            $"__UnityMcpPhase9_TestResults_{Guid.NewGuid():N}.xml");
        string absoluteTempResultsPath = Path.GetFullPath(tempResultsPath);
        bool tempResultsCreatedByTest = false;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(absoluteTempResultsPath));
            using (FileStream stream = new FileStream(
                       absoluteTempResultsPath,
                       FileMode.CreateNew,
                       FileAccess.Write,
                       FileShare.None))
            {
                tempResultsCreatedByTest = true;
                byte[] contents = Encoding.UTF8.GetBytes("<test-results />");
                stream.Write(contents, 0, contents.Length);
            }

            JObject openResultsDryRunResponse = await SendToolCallAsync("open_test_results", new JObject
            {
                ["outputPath"] = tempResultsPath,
                ["dryRun"] = true
            });
            JObject openResultsDryRun = GetStructuredContent(openResultsDryRunResponse);
            Assert.AreEqual(true, openResultsDryRun.Value<bool>("dryRun"));
            Assert.AreEqual(true, openResultsDryRun.Value<bool>("exists"));
        }
        finally
        {
            if (tempResultsCreatedByTest && File.Exists(absoluteTempResultsPath))
            {
                File.Delete(absoluteTempResultsPath);
            }
        }
    }

    [Test]
    public async Task RunTestsFiltered_PerformanceFilterWithoutOptIn_ReturnsValidationError()
    {
        JObject response = await SendToolCallAsync("run_tests_filtered", new JObject
        {
            ["mode"] = "EditMode",
            ["categoryNames"] = "Performance"
        });

        Assert.AreEqual(true, response["result"]?["isError"]?.Value<bool>());
        string errorText = GetToolErrorText(response);
        StringAssert.Contains("[validation_error]", errorText);
        StringAssert.Contains("includePerformanceTests=true", errorText);
    }

    private static (bool hadPolicy, string policy, bool hadAllowlist, string allowlist) CaptureMutationPolicyState()
    {
        bool hadPolicy = EditorPrefs.HasKey(MutationPolicyEditorPrefsKey);
        bool hadAllowlist = EditorPrefs.HasKey(ConfirmWriteAllowlistEditorPrefsKey);
        string policy = EditorPrefs.GetString(MutationPolicyEditorPrefsKey, string.Empty);
        string allowlist = EditorPrefs.GetString(ConfirmWriteAllowlistEditorPrefsKey, string.Empty);
        return (hadPolicy, policy, hadAllowlist, allowlist);
    }

    private static void RestoreMutationPolicyState((bool hadPolicy, string policy, bool hadAllowlist, string allowlist) original)
    {
        if (original.hadPolicy)
        {
            EditorPrefs.SetString(MutationPolicyEditorPrefsKey, original.policy ?? string.Empty);
        }
        else
        {
            EditorPrefs.DeleteKey(MutationPolicyEditorPrefsKey);
        }

        if (original.hadAllowlist)
        {
            EditorPrefs.SetString(ConfirmWriteAllowlistEditorPrefsKey, original.allowlist ?? string.Empty);
        }
        else
        {
            EditorPrefs.DeleteKey(ConfirmWriteAllowlistEditorPrefsKey);
        }

        UnityMCPServer.LogMutationPolicyStatus();
    }

    private static string GetToolErrorText(JObject toolCallResponse)
    {
        JObject result = toolCallResponse?["result"] as JObject;
        if (result == null)
        {
            return string.Empty;
        }

        JArray content = result["content"] as JArray;
        if (content == null || content.Count == 0)
        {
            return string.Empty;
        }

        return content[0]?["text"]?.ToString() ?? string.Empty;
    }

    private static Task<JObject> SendToolCallAsync(string toolName, JObject args)
    {
        return SendJsonRpcAsync(new JObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = Guid.NewGuid().ToString("N"),
            ["method"] = "tools/call",
            ["params"] = new JObject
            {
                ["name"] = toolName,
                ["arguments"] = args ?? new JObject()
            }
        });
    }

    private static Task<JObject> SendJsonRpcAsync(JObject payload)
    {
        return Task.Run(() => SendJsonRpcBlocking(payload));
    }

    private static JObject SendJsonRpcBlocking(JObject payload)
    {
        WebException lastWebException = null;
        for (int attempt = 1; attempt <= MaxRequestAttempts; attempt++)
        {
            try
            {
                byte[] bytes = Encoding.UTF8.GetBytes(payload.ToString(Formatting.None));
                HttpWebRequest request = (HttpWebRequest)WebRequest.Create(endpoint);
                request.Method = "POST";
                request.ContentType = "application/json";
                request.Accept = "application/json, text/event-stream";
                request.Timeout = RequestTimeoutMs;
                request.ReadWriteTimeout = RequestTimeoutMs;
                request.ContentLength = bytes.Length;

                using (Stream requestStream = request.GetRequestStream())
                {
                    requestStream.Write(bytes, 0, bytes.Length);
                }

                using (HttpWebResponse response = (HttpWebResponse)request.GetResponse())
                using (StreamReader reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
                {
                    string json = reader.ReadToEnd();
                    JToken parsedToken = JToken.Parse(json);
                    JObject parsed = parsedToken as JObject;
                    if (parsed == null && parsedToken is JArray batch && batch.Count > 0)
                    {
                        parsed = batch.First as JObject;
                    }

                    if (parsed == null)
                    {
                        Assert.Fail($"Unexpected JSON-RPC response payload: {json}");
                    }

                    JObject error = parsed["error"] as JObject;
                    if (error != null)
                    {
                        Assert.Fail($"JSON-RPC error {error.Value<int?>("code")}: {error.Value<string>("message")}");
                    }

                    return parsed;
                }
            }
            catch (WebException ex) when (attempt < MaxRequestAttempts && IsTransientWebException(ex))
            {
                lastWebException = ex;
                Thread.Sleep(250);
            }
        }

        if (lastWebException != null)
        {
            throw lastWebException;
        }

        Assert.Fail("JSON-RPC request failed after retries.");
        return null;
    }

    private static JObject GetStructuredContent(JObject toolCallResponse)
    {
        JObject result = toolCallResponse["result"] as JObject;
        Assert.IsNotNull(result);

        if (result.Value<bool?>("isError") == true)
        {
            JArray errorContent = result["content"] as JArray;
            string errorText = errorContent != null && errorContent.Count > 0
                ? errorContent[0]?["text"]?.ToString()
                : "Unknown tool error.";
            Assert.Fail($"Tool call failed: {errorText}");
        }

        JToken structured = result["structuredContent"];
        if (structured is JObject structuredObject)
        {
            return structuredObject;
        }
        if (structured is JArray structuredArray)
        {
            return new JObject { ["entries"] = structuredArray };
        }

        Assert.Fail($"Expected structuredContent in tool response, but none was present. Raw response: {toolCallResponse.ToString(Formatting.None)}");
        return null;
    }

    private static string ResolvePrefabRootPath(string prefabPath)
    {
        GameObject root = PrefabUtility.LoadPrefabContents(prefabPath);
        try
        {
            return root == null ? string.Empty : root.name;
        }
        finally
        {
            if (root != null)
            {
                PrefabUtility.UnloadPrefabContents(root);
            }
        }
    }

    private static bool DoesPrefabContainPath(string prefabPath, string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        GameObject root = PrefabUtility.LoadPrefabContents(prefabPath);
        try
        {
            if (root == null)
            {
                return false;
            }

            string[] segments = path.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length == 0 || !string.Equals(segments[0], root.name, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            Transform current = root.transform;
            for (int i = 1; i < segments.Length; i++)
            {
                Transform child = current.Find(segments[i]);
                if (child == null)
                {
                    return false;
                }

                current = child;
            }

            return true;
        }
        finally
        {
            if (root != null)
            {
                PrefabUtility.UnloadPrefabContents(root);
            }
        }
    }

    private void ResetPerTestState()
    {
        rootPath = string.Empty;
        tempPrefabPath = string.Empty;
        tempPrefabCreatedByTest = false;
    }

    private void ResetFixtureState()
    {
        ResetPerTestState();
        tempScenePath = string.Empty;
        tempSceneCreatedByTest = false;
        tempSceneFolderCreated = false;
        originalWasSafeUntitledScene = false;
        originalUntitledSceneSetup = NewSceneSetup.EmptyScene;
        serverWasRunning = false;
        originalSceneSetup = null;
        originalSelection = null;
        originalSelectionIds = null;
        originalActiveSelection = null;
        originalActiveSelectionId = default;
    }

    private void ResetFixtureScene()
    {
        if (!tempSceneCreatedByTest ||
            string.IsNullOrWhiteSpace(tempScenePath) ||
            AssetDatabase.LoadAssetAtPath<SceneAsset>(tempScenePath) == null)
        {
            return;
        }

        Selection.objects = Array.Empty<UnityEngine.Object>();
        Scene fixtureScene = SceneManager.GetSceneByPath(tempScenePath);
        if (!fixtureScene.IsValid() ||
            !fixtureScene.isLoaded ||
            SceneManager.sceneCount != 1)
        {
            fixtureScene = EditorSceneManager.OpenScene(
                tempScenePath,
                OpenSceneMode.Single);
        }
        else
        {
            SceneManager.SetActiveScene(fixtureScene);
        }

        GameObject[] roots = fixtureScene.GetRootGameObjects();
        for (int i = roots.Length - 1; i >= 0; i--)
        {
            if (roots[i] != null)
            {
                UnityEngine.Object.DestroyImmediate(roots[i]);
            }
        }

        Assert.IsTrue(
            EditorSceneManager.SaveScene(fixtureScene, tempScenePath),
            $"Failed to reset UnityMCP integration scene at {tempScenePath}.");
    }

    private void CaptureAndReplaceEditorScene()
    {
        if (PrefabStageUtility.GetCurrentPrefabStage() != null)
        {
            Assert.Ignore("UnityMCP integration tests do not run while a Prefab Stage is open because the stage cannot be restored reliably.");
        }

        originalSceneSetup = EditorSceneManager.GetSceneManagerSetup();
        CaptureEditorSelection();

        if (SceneManager.sceneCount == 1)
        {
            Scene onlyScene = SceneManager.GetSceneAt(0);
            GameObject[] roots = onlyScene.IsValid()
                ? onlyScene.GetRootGameObjects()
                : Array.Empty<GameObject>();
            bool isDefaultUntitledScene =
                roots.Length == 2 &&
                roots.Any(root => root != null && root.name == "Main Camera" && root.GetComponent<Camera>() != null) &&
                roots.Any(root => root != null && root.name == "Directional Light" && root.GetComponent<Light>() != null);
            originalWasSafeUntitledScene =
                onlyScene.IsValid() &&
                onlyScene.isLoaded &&
                string.IsNullOrWhiteSpace(onlyScene.path) &&
                !onlyScene.isDirty &&
                (roots.Length == 0 || isDefaultUntitledScene);
            originalUntitledSceneSetup = isDefaultUntitledScene
                ? NewSceneSetup.DefaultGameObjects
                : NewSceneSetup.EmptyScene;
        }

        for (int i = 0; i < SceneManager.sceneCount && !originalWasSafeUntitledScene; i++)
        {
            Scene scene = SceneManager.GetSceneAt(i);
            if (!scene.IsValid() || string.IsNullOrWhiteSpace(scene.path) || scene.isDirty)
            {
                Assert.Ignore(
                    "UnityMCP integration tests require all user scenes to be saved and clean so their setup can be restored safely. " +
                    $"Scene index={i}, name='{scene.name}', path='{scene.path}', loaded={scene.isLoaded}, " +
                    $"dirty={scene.isDirty}, roots={scene.rootCount} " +
                    $"[{string.Join(", ", scene.GetRootGameObjects().Select(root => $"'{root.name}' ({root.hideFlags})"))}], " +
                    $"totalScenes={SceneManager.sceneCount}.");
            }
        }

        tempSceneFolderCreated = !AssetDatabase.IsValidFolder(TempSceneFolder);
        if (tempSceneFolderCreated)
        {
            string folderGuid = AssetDatabase.CreateFolder("Assets", "__UnityMcpIntegrationTemp");
            Assert.IsFalse(string.IsNullOrWhiteSpace(folderGuid), "Failed to create UnityMCP integration temp folder.");
        }

        tempScenePath = $"{TempSceneFolder}/Integration_{Guid.NewGuid():N}.unity";
        Scene tempScene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
        bool tempSceneSaved = EditorSceneManager.SaveScene(tempScene, tempScenePath);
        tempSceneCreatedByTest = tempSceneSaved;
        Assert.IsTrue(
            tempSceneSaved,
            $"Failed to save UnityMCP integration scene at {tempScenePath}.");
    }

    private void RestoreEditorScene()
    {
        try
        {
            if (originalWasSafeUntitledScene)
            {
                EditorSceneManager.NewScene(originalUntitledSceneSetup, NewSceneMode.Single);
            }
            else if (originalSceneSetup != null && originalSceneSetup.Length > 0)
            {
                EditorSceneManager.RestoreSceneManagerSetup(originalSceneSetup);
            }
        }
        finally
        {
            if (tempSceneCreatedByTest && !string.IsNullOrWhiteSpace(tempScenePath))
            {
                AssetDatabase.DeleteAsset(tempScenePath);
                tempSceneCreatedByTest = false;
            }

            if (tempSceneFolderCreated &&
                AssetDatabase.IsValidFolder(TempSceneFolder) &&
                IsAssetFolderEmpty(TempSceneFolder))
            {
                AssetDatabase.DeleteAsset(TempSceneFolder);
            }

            RestoreEditorSelection();

            AssetDatabase.Refresh();
        }
    }

    private static bool IsAssetFolderEmpty(string assetFolderPath)
    {
        string absoluteFolderPath = Path.GetFullPath(assetFolderPath);
        return Directory.Exists(absoluteFolderPath) &&
               !Directory.EnumerateFileSystemEntries(absoluteFolderPath).Any();
    }

    private void CaptureEditorSelection()
    {
        originalSelection = Selection.objects ?? Array.Empty<UnityEngine.Object>();
        originalSelectionIds = new GlobalObjectId[originalSelection.Length];
        for (int i = 0; i < originalSelection.Length; i++)
        {
            UnityEngine.Object selectedObject = originalSelection[i];
            if (selectedObject != null)
            {
                originalSelectionIds[i] = GlobalObjectId.GetGlobalObjectIdSlow(selectedObject);
            }
        }

        originalActiveSelection = Selection.activeObject;
        if (originalActiveSelection != null)
        {
            originalActiveSelectionId = GlobalObjectId.GetGlobalObjectIdSlow(originalActiveSelection);
        }
    }

    private void RestoreEditorSelection()
    {
        if (originalSelection == null)
        {
            return;
        }

        UnityEngine.Object[] restoredSelection = new UnityEngine.Object[originalSelection.Length];
        int restoredCount = 0;
        for (int i = 0; i < originalSelection.Length; i++)
        {
            UnityEngine.Object restoredObject = ResolveSelectionObject(
                originalSelectionIds != null && i < originalSelectionIds.Length
                    ? originalSelectionIds[i]
                    : default,
                originalSelection[i]);
            if (restoredObject != null)
            {
                restoredSelection[restoredCount++] = restoredObject;
            }
        }

        if (restoredCount != restoredSelection.Length)
        {
            Array.Resize(ref restoredSelection, restoredCount);
        }

        Selection.objects = restoredSelection;

        UnityEngine.Object restoredActiveObject = ResolveSelectionObject(
            originalActiveSelectionId,
            originalActiveSelection);
        if (restoredActiveObject != null)
        {
            Selection.activeObject = restoredActiveObject;
        }
    }

    private static UnityEngine.Object ResolveSelectionObject(
        GlobalObjectId globalObjectId,
        UnityEngine.Object fallback)
    {
        if (globalObjectId.Equals(default(GlobalObjectId)))
        {
            return fallback;
        }

        UnityEngine.Object resolved = GlobalObjectId.GlobalObjectIdentifierToObjectSlow(globalObjectId);
        return resolved != null ? resolved : fallback;
    }

    private void EnsureTempPrefabDeleted()
    {
        if (tempPrefabCreatedByTest &&
            !string.IsNullOrWhiteSpace(tempPrefabPath) &&
            AssetDatabase.DeleteAsset(tempPrefabPath))
        {
            tempPrefabCreatedByTest = false;
            AssetDatabase.Refresh();
        }
    }

    private void CreateTempTestPrefab()
    {
        GameObject root = new GameObject("__Phase8Root");
        try
        {
            bool saved = PrefabUtility.SaveAsPrefabAsset(root, tempPrefabPath) != null;
            tempPrefabCreatedByTest = saved;
            Assert.IsTrue(saved, "Failed to create temp prefab for integration test.");
            AssetDatabase.Refresh();
        }
        finally
        {
            UnityEngine.Object.DestroyImmediate(root);
        }
    }

    private static bool IsTransientWebException(WebException ex)
    {
        if (ex == null)
        {
            return false;
        }

        switch (ex.Status)
        {
            case WebExceptionStatus.Timeout:
            case WebExceptionStatus.ConnectFailure:
            case WebExceptionStatus.ConnectionClosed:
            case WebExceptionStatus.KeepAliveFailure:
            case WebExceptionStatus.NameResolutionFailure:
            case WebExceptionStatus.ReceiveFailure:
            case WebExceptionStatus.SendFailure:
                return true;
            default:
                return false;
        }
    }

    private static void WaitForServerReady()
    {
        const int maxAttempts = 20;
        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            try
            {
                SendJsonRpcBlocking(new JObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = "ready-check",
                    ["method"] = "tools/list",
                    ["params"] = new JObject()
                });
                return;
            }
            catch (WebException)
            {
                Thread.Sleep(100);
            }
        }

        Assert.Fail("UnityMCP server did not become ready in time.");
    }
}
