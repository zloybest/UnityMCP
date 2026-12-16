using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

public static partial class UnityMCPServer
{
    private const string McpProtocolVersion = "2025-11-05";
    private const string McpServerName = "UnityMCP";
    private const string McpStatusResourceUri = "unitymcp://status";
    private const string McpCommandsResourceUri = "unitymcp://commands";
    private const string McpJournalTailResourceUri = "unitymcp://journal-tail";
    private const int McpJournalTailDefaultLines = 80;
    private const int McpJournalTailMaxLines = 400;
    private const string Vector3StringPattern = @"^\s*-?(?:\d+(?:\.\d+)?|\.\d+)(?:[eE][+-]?\d+)?\s*,\s*-?(?:\d+(?:\.\d+)?|\.\d+)(?:[eE][+-]?\d+)?\s*,\s*-?(?:\d+(?:\.\d+)?|\.\d+)(?:[eE][+-]?\d+)?\s*$";

    private static readonly string[] EditOrPlayModeEnum = { "EditMode", "PlayMode" };
    private static readonly string[] PlayPauseModeEnum = { "toggle", "pause", "resume", "unpause" };
    private static readonly string[] SearchMethodEnum = { "name", "tag", "component", "path" };
    private static readonly string[] PrimitiveTypeEnum = { "Sphere", "Capsule", "Cylinder", "Cube", "Plane", "Quad", "Empty", "UIEmpty" };
    private static readonly string[] ListGameObjectsModeEnum = { "paths", "detailed" };
    private static readonly string[] AssetReferencesModeEnum = { "both", "dependencies", "referencers" };

    private static readonly string McpSessionId = Guid.NewGuid().ToString("N");
    private static readonly string[] McpCommandTools =
    {
        "ping",
        "get_editor_state",
        "play_state",
        "play_start",
        "play_stop",
        "play_pause",
        "play_step",
        "input_sequence_start",
        "input_sequence_status",
        "input_sequence_cancel",
        "devtools_toggle_f3",
        "devtools_toggle_f4",
        "net_start_host",
        "net_start_client",
        "net_shutdown",
        "net_status",
        "net_list_spawned_objects",
        "net_metrics_snapshot",
        "profiler_capture_start",
        "profiler_capture_stop",
        "profiler_frame_details",
        "profiler_worst_cpu_frames",
        "profiler_worst_gc_frames",
        "memory_snapshot",
        "memory_diff",
        "refresh",
        "capture_game_view",
        "get_console",
        "clear_console",
        "run_tests",
        "run_tests_filtered",
        "get_test_job",
        "build_player",
        "build_status",
        "open_test_results",
        "scene_load",
        "scene_create",
        "scene_validate",
        "open_scene",
        "scene_save",
        "save_scene",
        "scene_get_data",
        "scene_hierarchy",
        "scene_list_opened",
        "scene_set_active",
        "scene_unload",
        "find_gameobjects",
        "component_get",
        "component_list",
        "list_gameobjects",
        "gameobject_duplicate",
        "get_gameobject",
        "get_gameobject_full",
        "assets_find",
        "assets_create",
        "assets_material_create",
        "assets_shader_list_all",
        "assets_get_data",
        "assets_create_folder",
        "assets_copy",
        "assets_move",
        "assets_delete",
        "find_asset_references",
        "editor_selection_get",
        "editor_selection_set",
        "create_gameobject",
        "create_prefab",
        "create_prefab_variant",
        "instantiate_prefab_in_scene",
        "delete_gameobject",
        "rename_gameobject",
        "parent_gameobject",
        "set_layer",
        "set_tag",
        "tags_layers_list",
        "set_transform",
        "manage_component",
        "prefab_hierarchy",
        "prefab_get_gameobject",
        "prefab_set_transform",
        "prefab_manage_component",
        "prefab_create_object",
        "prefab_delete_object"
    };

    private static readonly HashSet<string> McpCommandToolSet = new HashSet<string>(McpCommandTools, StringComparer.OrdinalIgnoreCase);

    private static bool TryHandleMcpJsonRpc(UnityMcpHttpContext context, string body, long startedUnixMs)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return false;
        }

        JObject requestObject;
        try
        {
            requestObject = JObject.Parse(body);
        }
        catch
        {
            return false;
        }

        if (!string.Equals(requestObject.Value<string>("jsonrpc"), "2.0", StringComparison.Ordinal) ||
            requestObject["method"] == null)
        {
            return false;
        }

        HandleMcpJsonRpc(context, requestObject, startedUnixMs);
        return true;
    }

    private static void HandleMcpJsonRpc(UnityMcpHttpContext context, JObject requestObject, long startedUnixMs)
    {
        string method = requestObject.Value<string>("method") ?? string.Empty;
        JToken idToken = requestObject["id"];
        JObject parameters = requestObject["params"] as JObject ?? new JObject();

        switch (method)
        {
            case "initialize":
                if (idToken == null)
                {
                    WriteJsonRpcError(context, null, -32600, "initialize requires id.");
                    return;
                }

                string clientProtocol = parameters.Value<string>("protocolVersion");
                string negotiatedProtocol = string.IsNullOrWhiteSpace(clientProtocol) ? McpProtocolVersion : clientProtocol;
                JObject initializeResult = new JObject
                {
                    ["protocolVersion"] = negotiatedProtocol,
                    ["capabilities"] = new JObject
                    {
                        ["tools"] = new JObject(),
                        ["resources"] = new JObject()
                    },
                    ["serverInfo"] = new JObject
                    {
                        ["name"] = McpServerName,
                        ["version"] = ServerVersion
                    },
                    ["instructions"] = "MCP for Unity Editor operations. Prefer these tools over direct file manipulation. UnityMCP can be temporarily unavailable during a Unity domain reload; retry after 5-10 seconds. If it remains unavailable after several attempts, use another solution or ask the user for help. Use tools/call for command execution. The legacy command API remains available."
                };

                WriteJsonRpcResult(context, idToken, initializeResult);
                return;

            case "notifications/initialized":
                WriteNoContentResponse(context, 204);
                return;

            case "ping":
                if (idToken == null)
                {
                    WriteNoContentResponse(context, 204);
                    return;
                }

                WriteJsonRpcResult(context, idToken, new JObject());
                return;

            case "tools/list":
                if (idToken == null)
                {
                    WriteNoContentResponse(context, 204);
                    return;
                }

                WriteJsonRpcResult(context, idToken, BuildToolsListResult());
                return;

            case "tools/call":
                if (idToken == null)
                {
                    WriteNoContentResponse(context, 204);
                    return;
                }

                HandleToolsCall(context, idToken, parameters, startedUnixMs);
                return;

            case "resources/list":
                if (idToken == null)
                {
                    WriteNoContentResponse(context, 204);
                    return;
                }

                WriteJsonRpcResult(context, idToken, BuildResourcesListResult());
                return;

            case "resources/templates/list":
                if (idToken == null)
                {
                    WriteNoContentResponse(context, 204);
                    return;
                }

                WriteJsonRpcResult(context, idToken, new JObject
                {
                    ["resourceTemplates"] = new JArray()
                });
                return;

            case "resources/read":
                if (idToken == null)
                {
                    WriteNoContentResponse(context, 204);
                    return;
                }

                HandleResourcesRead(context, idToken, parameters);
                return;

            case "prompts/list":
                if (idToken == null)
                {
                    WriteNoContentResponse(context, 204);
                    return;
                }

                WriteJsonRpcResult(context, idToken, new JObject
                {
                    ["prompts"] = new JArray()
                });
                return;

            case "logging/setLevel":
                if (idToken == null)
                {
                    WriteNoContentResponse(context, 204);
                    return;
                }

                WriteJsonRpcResult(context, idToken, new JObject());
                return;

            default:
                if (idToken == null)
                {
                    WriteNoContentResponse(context, 204);
                    return;
                }

                WriteJsonRpcError(context, idToken, -32601, $"Method not found: {method}");
                return;
        }
    }

    private static JObject BuildToolsListResult()
    {
        JArray tools = new JArray();
        for (int i = 0; i < McpCommandTools.Length; i++)
        {
            string command = McpCommandTools[i];
            tools.Add(new JObject
            {
                ["name"] = command,
                ["description"] = GetToolDescription(command),
                ["inputSchema"] = BuildToolInputSchema(command)
            });
        }

        return new JObject
        {
            ["tools"] = tools
        };
    }

    private static JObject BuildToolInputSchema(string command)
    {
        JObject properties = new JObject();
        JArray required = new JArray();

        AddStringSchema(properties, "requestId", "Client-supplied request id for tracing.");
        AddStringSchema(properties, "authToken", "Optional auth token when server auth is configured.");
        AddStringSchema(properties, "idempotencyKey", "Optional idempotency key for retry-safe mutation requests.");
        AddBooleanSchema(properties, "confirmWrite", "Required under ConfirmWrite mutation policy unless allowlisted.");
        AddBooleanSchema(properties, "dryRun", "If true for mutating commands, return simulated success without applying changes.");
        AddIntegerSchema(properties, "timeoutMs", "Request timeout in milliseconds.", minimum: 1000, maximum: 180000);

        switch (command)
        {
            case "refresh":
                AddBooleanSchema(properties, "compile", "Request script compilation after refresh.");
                AddBooleanSchema(properties, "waitForReady", "Hint to wait for editor ready state.");
                break;

            case "get_console":
                AddIntegerSchema(properties, "count", "Maximum number of entries to return.", minimum: 1, maximum: 500);
                AddStringSchema(properties, "logTypes", "Comma-separated log types: error,warning,log.");
                AddBooleanSchema(properties, "includeStacktrace", "Include stack traces in response.");
                AddStringSchema(properties, "filterText", "Case-insensitive message substring filter.");
                break;

            case "run_tests":
                AddStringSchema(properties, "mode", "Test mode: EditMode or PlayMode.", enumValues: EditOrPlayModeEnum);
                AddBooleanSchema(properties, "includePerformanceTests", "Opt-in to execute deterministic performance suite tests for this run (default false).");
                break;

            case "run_tests_filtered":
                AddStringSchema(properties, "mode", "Test mode: EditMode or PlayMode.", enumValues: EditOrPlayModeEnum);
                AddBooleanSchema(properties, "includePerformanceTests", "Opt-in to execute deterministic performance suite tests for this run (default false).");
                AddStringSchema(properties, "testFilter", "Optional regex group filter (mapped to groupNames).");
                AddStringSchema(properties, "testNames", "Comma-separated full test names.");
                AddStringSchema(properties, "groupNames", "Comma-separated regex group filters (fixtures/namespaces).");
                AddStringSchema(properties, "categoryNames", "Comma-separated NUnit category names.");
                AddStringSchema(properties, "assemblyNames", "Comma-separated test assembly names.");
                break;

            case "build_player":
                AddStringSchema(properties, "buildTarget", "Build target (default StandaloneWindows64).");
                AddStringSchema(properties, "outputPath", "Build output path (.exe for Windows).");
                AddStringSchema(properties, "buildScenes", "Optional comma-separated scene asset paths; defaults to enabled build scenes.");
                AddBooleanSchema(properties, "developmentBuild", "Enable development build option.");
                AddBooleanSchema(properties, "allowDebugging", "Enable script debugging in development build.");
                AddBooleanSchema(properties, "cleanBuild", "Request clean build cache when supported.");
                break;

            case "build_status":
                break;

            case "open_test_results":
                AddStringSchema(properties, "outputPath", "Optional explicit TestResults.xml path; otherwise auto-resolve latest.");
                break;

            case "play_pause":
                AddStringSchema(properties, "mode", "Pause mode: toggle (default), pause, resume.", enumValues: PlayPauseModeEnum);
                break;

            case "play_start":
                AddStringSchema(
                    properties,
                    "playModeConfig",
                    "Optional Play Mode Framework configuration asset path or exact asset name (for example Assets/Settings/PlayMode/Game.asset). Starts the default solo mode when omitted.");
                break;

            case "play_step":
                break;

            case "input_sequence_start":
                AddStringSchema(properties, "inputSequence", "Sequence script. Commands separated by ';'. Example: 'tap keyboard/f3; wait_frames 1; tap keyboard/f4'.");
                AddIntegerSchema(properties, "repeatCount", "Optional number of repetitions (default 1).", minimum: 1, maximum: 1000);
                AddRequired(required, "inputSequence");
                break;

            case "input_sequence_status":
                AddStringSchema(properties, "sequenceId", "Sequence id returned by input_sequence_start.");
                AddRequired(required, "sequenceId");
                break;

            case "input_sequence_cancel":
                AddStringSchema(properties, "sequenceId", "Sequence id returned by input_sequence_start.");
                AddRequired(required, "sequenceId");
                break;

            case "devtools_toggle_f3":
            case "devtools_toggle_f4":
                break;

            case "net_start_host":
                break;

            case "net_start_client":
                AddStringSchema(properties, "joinCode", "Optional relay join code override before connect.");
                break;

            case "net_shutdown":
                break;

            case "net_status":
                break;

            case "net_list_spawned_objects":
                AddIntegerSchema(properties, "maxCount", "Maximum spawned objects returned.", minimum: 1, maximum: 2000);
                break;

            case "net_metrics_snapshot":
                break;

            case "profiler_capture_start":
                AddIntegerSchema(properties, "maxCount", "Maximum profiler samples kept in capture ring buffer.", minimum: 32, maximum: 20000);
                break;

            case "profiler_capture_stop":
                break;

            case "profiler_frame_details":
                AddStringSchema(properties, "captureId", "Optional capture id to validate against current/last capture.");
                AddIntegerSchema(properties, "sampleIndex", "Optional sampled frame index from UnityMCP capture; resolves to stored Unity profiler frame.", minimum: 0, maximum: 2000000);
                AddIntegerSchema(properties, "frameIndex", "Optional explicit Unity profiler frame index override.", minimum: 0, maximum: 2000000);
                AddIntegerSchema(properties, "threadIndex", "Optional profiler thread index; defaults to main thread when available.", minimum: 0, maximum: 512);
                AddIntegerSchema(properties, "depth", "Maximum sample-tree depth returned.", minimum: 1, maximum: 32);
                AddIntegerSchema(properties, "count", "Maximum sample nodes returned.", minimum: 1, maximum: 2000);
                break;

            case "profiler_worst_cpu_frames":
                AddStringSchema(properties, "captureId", "Optional capture id to validate against current/last capture.");
                AddIntegerSchema(properties, "count", "Maximum number of worst frames returned.", minimum: 1, maximum: 200);
                break;

            case "profiler_worst_gc_frames":
                AddStringSchema(properties, "captureId", "Optional capture id to validate against current/last capture.");
                AddIntegerSchema(properties, "count", "Maximum number of worst frames returned.", minimum: 1, maximum: 200);
                break;

            case "memory_snapshot":
                AddStringSchema(properties, "name", "Optional snapshot label.");
                AddStringSchema(properties, "outputPath", "Optional project-relative or absolute .json output file path.");
                break;

            case "memory_diff":
                AddStringSchema(properties, "baseSnapshotId", "Optional baseline snapshot id; defaults to previous snapshot.");
                AddStringSchema(properties, "targetSnapshotId", "Optional target snapshot id; defaults to latest snapshot.");
                break;

            case "get_test_job":
                AddStringSchema(properties, "jobId", "Job id previously returned by run_tests.");
                AddRequired(required, "jobId");
                break;

            case "scene_load":
            case "open_scene":
                AddStringSchema(properties, "scenePath", "Scene asset path (Assets/... .unity).");
                AddRequired(required, "scenePath");
                break;

            case "scene_create":
                AddStringSchema(properties, "scenePath", "Scene asset path to create (Assets/... .unity).");
                AddRequired(required, "scenePath");
                break;

            case "scene_validate":
                AddStringSchema(properties, "scenePath", "Optional open scene path/name; active scene when omitted.");
                break;

            case "scene_save":
            case "save_scene":
                AddStringSchema(properties, "scenePath", "Optional save target path; saves active scene when omitted.");
                break;

            case "scene_get_data":
                AddStringSchema(properties, "scenePath", "Optional open scene path/name; active scene when omitted.");
                break;

            case "scene_hierarchy":
                AddBooleanSchema(properties, "includeInactive", "Include inactive objects.");
                AddIntegerSchema(properties, "cursor", "Pagination cursor.", minimum: 0);
                AddIntegerSchema(properties, "pageSize", "Page size.", minimum: 1, maximum: 2000);
                AddIntegerSchema(properties, "maxCount", "Legacy page size alias.", minimum: 1, maximum: 2000);
                break;

            case "scene_list_opened":
                break;

            case "scene_set_active":
                AddStringSchema(properties, "scenePath", "Scene path or scene name for an already open scene.");
                AddRequired(required, "scenePath");
                break;

            case "scene_unload":
                AddStringSchema(properties, "scenePath", "Scene path or scene name for an already open scene.");
                AddRequired(required, "scenePath");
                break;

            case "find_gameobjects":
                AddStringSchema(properties, "searchTerm", "Search value (required).");
                AddStringSchema(properties, "searchMethod", "Search mode: name, tag, component, or path.", enumValues: SearchMethodEnum);
                AddBooleanSchema(properties, "includeInactive", "Include inactive objects.");
                AddIntegerSchema(properties, "cursor", "Pagination cursor.", minimum: 0);
                AddIntegerSchema(properties, "pageSize", "Page size.", minimum: 1, maximum: 2000);
                AddIntegerSchema(properties, "maxCount", "Legacy page size alias.", minimum: 1, maximum: 2000);
                AddRequired(required, "searchTerm");
                break;

            case "component_get":
                AddStringSchema(properties, "targetPath", "Target object path.");
                AddStringSchema(properties, "componentType", "Component type name.");
                AddBooleanSchema(properties, "includeInactive", "Include inactive objects while resolving.");
                AddRequired(required, "targetPath");
                AddRequired(required, "componentType");
                break;

            case "component_list":
                AddStringSchema(properties, "searchTerm", "Optional component-name filter.");
                AddIntegerSchema(properties, "pageSize", "Page size alias for maxCount.", minimum: 1, maximum: 5000);
                AddIntegerSchema(properties, "maxCount", "Maximum component entries returned.", minimum: 1, maximum: 5000);
                break;

            case "list_gameobjects":
                AddStringSchema(properties, "mode", "Response mode: paths (default) or detailed.", enumValues: ListGameObjectsModeEnum);
                AddStringSchema(properties, "searchTerm", "Optional name/path contains filter.");
                AddBooleanSchema(properties, "includeInactive", "Include inactive objects.");
                AddIntegerSchema(properties, "cursor", "Pagination cursor.", minimum: 0);
                AddIntegerSchema(properties, "pageSize", "Page size.", minimum: 1, maximum: 2000);
                AddIntegerSchema(properties, "maxCount", "Legacy page size alias.", minimum: 1, maximum: 2000);
                break;

            case "gameobject_duplicate":
                AddStringSchema(properties, "targetPath", "Target object path.");
                AddStringSchema(properties, "name", "Optional override name for duplicate.");
                AddStringSchema(properties, "parentPath", "Optional new parent path for duplicate.");
                AddBooleanSchema(properties, "worldSpace", "Keep world transform when reparenting.");
                AddRequired(required, "targetPath");
                break;

            case "get_gameobject":
                AddStringSchema(properties, "targetPath", "Target object path.");
                AddBooleanSchema(properties, "includeInactive", "Include inactive objects while resolving.");
                AddRequired(required, "targetPath");
                break;

            case "get_gameobject_full":
                AddStringSchema(properties, "targetPath", "Target object path.");
                AddBooleanSchema(properties, "includeInactive", "Include inactive objects while resolving.");
                AddRequired(required, "targetPath");
                break;

            case "assets_find":
                AddStringSchema(properties, "searchTerm", "AssetDatabase search query (e.g. t:Prefab player).");
                AddBooleanSchema(properties, "includePackages", "Include Packages/ assets in results.");
                AddIntegerSchema(properties, "pageSize", "Page size alias for maxCount.", minimum: 1, maximum: 5000);
                AddIntegerSchema(properties, "maxCount", "Maximum asset paths returned.", minimum: 1, maximum: 5000);
                AddRequired(required, "searchTerm");
                break;

            case "assets_create":
                AddStringSchema(properties, "assetPath", "Asset file path under Assets/ to create.");
                AddStringSchema(properties, "content", "Optional UTF-8 text content for the created asset file.");
                AddBooleanSchema(properties, "overwrite", "Overwrite existing file when true.");
                AddRequired(required, "assetPath");
                break;

            case "assets_material_create":
                AddStringSchema(properties, "outputPath", "Material output path under Assets/ (.mat extension optional).");
                AddStringSchema(properties, "shaderName", "Optional shader name. Defaults to Standard.");
                AddBooleanSchema(properties, "overwrite", "Overwrite existing material when true.");
                AddRequired(required, "outputPath");
                break;

            case "assets_shader_list_all":
                AddStringSchema(properties, "searchTerm", "Optional shader name contains filter.");
                AddIntegerSchema(properties, "pageSize", "Page size alias for maxCount.", minimum: 1, maximum: 20000);
                AddIntegerSchema(properties, "maxCount", "Maximum shader names returned.", minimum: 1, maximum: 20000);
                break;

            case "assets_get_data":
                AddStringSchema(properties, "assetPath", "Asset path under Assets/ or Packages/.");
                AddBooleanSchema(properties, "includeDependencies", "Include dependency asset paths.");
                AddRequired(required, "assetPath");
                break;

            case "assets_create_folder":
                AddStringSchema(properties, "parentPath", "Parent folder path under Assets/.");
                AddStringSchema(properties, "name", "New folder name.");
                AddRequired(required, "parentPath");
                AddRequired(required, "name");
                break;

            case "assets_copy":
                AddStringSchema(properties, "assetPath", "Source asset path under Assets/.");
                AddStringSchema(properties, "outputPath", "Destination asset path under Assets/.");
                AddRequired(required, "assetPath");
                AddRequired(required, "outputPath");
                break;

            case "assets_move":
                AddStringSchema(properties, "assetPath", "Source asset path under Assets/.");
                AddStringSchema(properties, "outputPath", "Destination asset path under Assets/.");
                AddRequired(required, "assetPath");
                AddRequired(required, "outputPath");
                break;

            case "assets_delete":
                AddStringSchema(properties, "assetPath", "Asset path under Assets/ to delete.");
                AddRequired(required, "assetPath");
                break;

            case "find_asset_references":
                AddStringSchema(properties, "assetPath", "Asset path to inspect (Assets/... or Packages/...).");
                AddStringSchema(properties, "mode", "Reference mode: both (default), dependencies, referencers.", enumValues: AssetReferencesModeEnum);
                AddBooleanSchema(properties, "recursive", "Use recursive dependency traversal.");
                AddBooleanSchema(properties, "includePackages", "Include references under Packages/.");
                AddIntegerSchema(properties, "maxCount", "Maximum results per dependencies/referencers list.", minimum: 1, maximum: 5000);
                AddIntegerSchema(properties, "pageSize", "Alias of maxCount.", minimum: 1, maximum: 5000);
                AddRequired(required, "assetPath");
                break;

            case "editor_selection_get":
                break;

            case "editor_selection_set":
                AddStringSchema(properties, "targetPath", "Optional single target (scene hierarchy path or asset path).");
                AddStringSchema(properties, "pathsCsv", "Optional comma-separated list of additional targets.");
                break;

            case "create_gameobject":
                AddStringSchema(properties, "name", "Name of the new scene object.");
                AddStringSchema(properties, "parentPath", "Optional parent object path.");
                AddStringSchema(properties, "primitiveType", "Optional primitive type: Sphere, Capsule, Cylinder, Cube, Plane, Quad, Empty, UIEmpty.", enumValues: PrimitiveTypeEnum);
                AddBooleanSchema(properties, "worldSpace", "Apply position/rotation in world space when true.");
                AddStringSchema(properties, "position", "Vector3 as x,y,z.", pattern: Vector3StringPattern);
                AddStringSchema(properties, "rotation", "Vector3 euler as x,y,z.", pattern: Vector3StringPattern);
                AddStringSchema(properties, "scale", "Vector3 scale as x,y,z.", pattern: Vector3StringPattern);
                AddRequired(required, "name");
                break;

            case "capture_game_view":
                AddStringSchema(properties, "outputPath", "Project-relative or absolute output path for PNG capture.");
                AddIntegerSchema(properties, "superSize", "Screenshot supersize multiplier.", minimum: 1, maximum: 4);
                break;

            case "create_prefab":
                AddStringSchema(properties, "targetPath", "Scene object path to convert into prefab.");
                AddStringSchema(properties, "outputPath", "Prefab output path under Assets/ (optional).");
                AddStringSchema(properties, "name", "Optional fallback prefab name when outputPath omits filename.");
                AddRequired(required, "targetPath");
                break;

            case "create_prefab_variant":
                AddStringSchema(properties, "prefabPath", "Source prefab asset path.");
                AddStringSchema(properties, "outputPath", "Prefab variant output path under Assets/ (optional).");
                AddStringSchema(properties, "name", "Optional fallback variant name when outputPath omits filename.");
                AddRequired(required, "prefabPath");
                break;

            case "instantiate_prefab_in_scene":
                AddStringSchema(properties, "prefabPath", "Prefab asset path.");
                AddStringSchema(properties, "name", "Optional instance name override.");
                AddStringSchema(properties, "parentPath", "Optional parent object path.");
                AddBooleanSchema(properties, "worldSpace", "Apply position/rotation in world space when true.");
                AddStringSchema(properties, "position", "Vector3 as x,y,z.", pattern: Vector3StringPattern);
                AddStringSchema(properties, "rotation", "Vector3 euler as x,y,z.", pattern: Vector3StringPattern);
                AddStringSchema(properties, "scale", "Vector3 scale as x,y,z.", pattern: Vector3StringPattern);
                AddRequired(required, "prefabPath");
                break;

            case "delete_gameobject":
                AddStringSchema(properties, "targetPath", "Target object path.");
                AddRequired(required, "targetPath");
                break;

            case "rename_gameobject":
                AddStringSchema(properties, "targetPath", "Target object path.");
                AddStringSchema(properties, "name", "New object name.");
                AddRequired(required, "targetPath");
                AddRequired(required, "name");
                break;

            case "parent_gameobject":
                AddStringSchema(properties, "targetPath", "Child object path.");
                AddStringSchema(properties, "parentPath", "Parent object path. Empty value unparents to scene root.");
                AddBooleanSchema(properties, "worldSpace", "Keep world transform when true.");
                AddRequired(required, "targetPath");
                break;

            case "set_layer":
                AddStringSchema(properties, "targetPath", "Target object path.");
                AddStringSchema(properties, "layer", "Layer name or index.");
                AddRequired(required, "targetPath");
                AddRequired(required, "layer");
                break;

            case "set_tag":
                AddStringSchema(properties, "targetPath", "Target object path.");
                AddStringSchema(properties, "tagName", "Existing Unity tag.");
                AddRequired(required, "targetPath");
                AddRequired(required, "tagName");
                break;

            case "tags_layers_list":
                break;

            case "set_transform":
                AddStringSchema(properties, "targetPath", "Target object path.");
                AddBooleanSchema(properties, "worldSpace", "Apply position/rotation in world space when true.");
                AddStringSchema(properties, "position", "Vector3 as x,y,z.", pattern: Vector3StringPattern);
                AddStringSchema(properties, "rotation", "Vector3 euler as x,y,z.", pattern: Vector3StringPattern);
                AddStringSchema(properties, "scale", "Vector3 scale as x,y,z.", pattern: Vector3StringPattern);
                AddBooleanSchema(properties, "includeInactive", "Include inactive objects while resolving.");
                AddRequired(required, "targetPath");
                break;

            case "manage_component":
                AddStringSchema(properties, "action", "Action: add, remove, set_property.");
                AddStringSchema(properties, "targetPath", "Target object path.");
                AddStringSchema(properties, "componentType", "Component type name.");
                AddStringSchema(properties, "propertyName", "Property/field name for set_property action.");
                AddStringSchema(properties, "value", "String value for set_property conversion.");
                AddBooleanSchema(properties, "includeInactive", "Include inactive objects while resolving.");
                AddRequired(required, "action");
                AddRequired(required, "targetPath");
                AddRequired(required, "componentType");
                break;

            case "prefab_hierarchy":
                AddStringSchema(properties, "prefabPath", "Prefab asset path.");
                AddBooleanSchema(properties, "includeInactive", "Include inactive prefab objects.");
                AddIntegerSchema(properties, "cursor", "Pagination cursor.", minimum: 0);
                AddIntegerSchema(properties, "pageSize", "Page size.", minimum: 1, maximum: 2000);
                AddIntegerSchema(properties, "maxCount", "Legacy page size alias.", minimum: 1, maximum: 2000);
                AddRequired(required, "prefabPath");
                break;

            case "prefab_get_gameobject":
                AddStringSchema(properties, "prefabPath", "Prefab asset path.");
                AddStringSchema(properties, "targetPath", "Target object path inside prefab.");
                AddBooleanSchema(properties, "includeInactive", "Include inactive prefab objects while resolving.");
                AddRequired(required, "prefabPath");
                AddRequired(required, "targetPath");
                break;

            case "prefab_set_transform":
                AddStringSchema(properties, "prefabPath", "Prefab asset path.");
                AddStringSchema(properties, "targetPath", "Target object path inside prefab.");
                AddBooleanSchema(properties, "worldSpace", "Apply position/rotation in world space when true.");
                AddStringSchema(properties, "position", "Vector3 as x,y,z.", pattern: Vector3StringPattern);
                AddStringSchema(properties, "rotation", "Vector3 euler as x,y,z.", pattern: Vector3StringPattern);
                AddStringSchema(properties, "scale", "Vector3 scale as x,y,z.", pattern: Vector3StringPattern);
                AddBooleanSchema(properties, "includeInactive", "Include inactive prefab objects while resolving.");
                AddRequired(required, "prefabPath");
                AddRequired(required, "targetPath");
                break;

            case "prefab_manage_component":
                AddStringSchema(properties, "prefabPath", "Prefab asset path.");
                AddStringSchema(properties, "action", "Action: add, remove, set_property.");
                AddStringSchema(properties, "targetPath", "Target object path inside prefab.");
                AddStringSchema(properties, "componentType", "Component type name.");
                AddStringSchema(properties, "propertyName", "Property/field name for set_property action.");
                AddStringSchema(properties, "value", "String value for set_property conversion.");
                AddBooleanSchema(properties, "includeInactive", "Include inactive prefab objects while resolving.");
                AddRequired(required, "prefabPath");
                AddRequired(required, "action");
                AddRequired(required, "targetPath");
                AddRequired(required, "componentType");
                break;

            case "prefab_create_object":
                AddStringSchema(properties, "prefabPath", "Prefab asset path.");
                AddStringSchema(properties, "name", "Name of new object.");
                AddStringSchema(properties, "parentPath", "Optional parent path inside prefab.");
                AddStringSchema(properties, "primitiveType", "Optional primitive type: Sphere, Capsule, Cylinder, Cube, Plane, Quad, Empty, UIEmpty.", enumValues: PrimitiveTypeEnum);
                AddBooleanSchema(properties, "worldSpace", "Apply position/rotation in world space when true.");
                AddStringSchema(properties, "position", "Vector3 as x,y,z.", pattern: Vector3StringPattern);
                AddStringSchema(properties, "rotation", "Vector3 euler as x,y,z.", pattern: Vector3StringPattern);
                AddStringSchema(properties, "scale", "Vector3 scale as x,y,z.", pattern: Vector3StringPattern);
                AddRequired(required, "prefabPath");
                AddRequired(required, "name");
                break;

            case "prefab_delete_object":
                AddStringSchema(properties, "prefabPath", "Prefab asset path.");
                AddStringSchema(properties, "targetPath", "Target object path inside prefab.");
                AddRequired(required, "prefabPath");
                AddRequired(required, "targetPath");
                break;
        }

        JObject schema = new JObject
        {
            ["type"] = "object",
            ["properties"] = properties,
            ["additionalProperties"] = false
        };

        if (required.Count > 0)
        {
            schema["required"] = required;
        }

        return schema;
    }

    private static void AddStringSchema(JObject properties, string name, string description, string[] enumValues = null, string pattern = null)
    {
        JObject schema = new JObject
        {
            ["type"] = "string",
            ["description"] = description
        };

        if (enumValues != null && enumValues.Length > 0)
        {
            JArray enumArray = new JArray();
            for (int i = 0; i < enumValues.Length; i++)
            {
                if (!string.IsNullOrWhiteSpace(enumValues[i]))
                {
                    enumArray.Add(enumValues[i]);
                }
            }

            if (enumArray.Count > 0)
            {
                schema["enum"] = enumArray;
            }
        }

        if (!string.IsNullOrWhiteSpace(pattern))
        {
            schema["pattern"] = pattern;
        }

        properties[name] = schema;
    }

    private static void AddBooleanSchema(JObject properties, string name, string description)
    {
        properties[name] = new JObject
        {
            ["type"] = "boolean",
            ["description"] = description
        };
    }

    private static void AddIntegerSchema(JObject properties, string name, string description, int? minimum = null, int? maximum = null)
    {
        JObject schema = new JObject
        {
            ["type"] = "integer",
            ["description"] = description
        };

        if (minimum.HasValue)
        {
            schema["minimum"] = minimum.Value;
        }

        if (maximum.HasValue)
        {
            schema["maximum"] = maximum.Value;
        }

        properties[name] = schema;
    }

    private static void AddRequired(JArray required, string name)
    {
        for (int i = 0; i < required.Count; i++)
        {
            if (string.Equals(required[i]?.ToString(), name, StringComparison.Ordinal))
            {
                return;
            }
        }

        required.Add(name);
    }

    private static string GetToolDescription(string command)
    {
        switch (command)
        {
            case "ping":
                return "Health check for UnityMCP server.";
            case "get_editor_state":
                return "Returns Unity editor state, including isCompiling, isUpdating, scriptCompilationFailed and the active scene.";
            case "play_state":
                return "Returns current play mode state.";
            case "play_start":
                return "Requests Unity editor enter default solo play mode or starts a Play Mode Framework configuration such as a Multiplayer Play Mode scenario.";
            case "play_stop":
                return "Requests Unity editor exit play mode.";
            case "play_pause":
                return "Toggles or sets Unity play mode pause state.";
            case "play_step":
                return "Steps one frame when Unity is paused in play mode.";
            case "input_sequence_start":
                return "Starts asynchronous scripted input sequence playback in play mode.";
            case "input_sequence_status":
                return "Returns status for a previously started input sequence.";
            case "input_sequence_cancel":
                return "Cancels an active input sequence.";
            case "devtools_toggle_f3":
                return "Toggles DevTools F3 mouse override directly in play mode.";
            case "devtools_toggle_f4":
                return "Toggles DevTools F4 balance panel directly in play mode.";
            case "net_start_host":
                return "Starts a host through an optional project session manager or Netcode for GameObjects fallback.";
            case "net_start_client":
                return "Starts a client through an optional project session manager or Netcode for GameObjects fallback.";
            case "net_shutdown":
                return "Shuts down active Netcode session.";
            case "net_status":
                return "Returns optional Netcode/session-manager status when those integrations are installed.";
            case "net_list_spawned_objects":
                return "Lists currently spawned NetworkObjects.";
            case "net_metrics_snapshot":
                return "Returns lightweight network metrics snapshot (RTT and peers).";
            case "profiler_capture_start":
                return "Starts lightweight editor profiler capture sampling.";
            case "profiler_capture_stop":
                return "Stops active lightweight editor profiler capture sampling.";
            case "profiler_frame_details":
                return "Returns hierarchical sample data for one Unity profiler frame and thread from current or last capture.";
            case "profiler_worst_cpu_frames":
                return "Returns highest CPU-time frame samples from current or last profiler capture.";
            case "profiler_worst_gc_frames":
                return "Returns highest GC-pressure frame samples from current or last profiler capture.";
            case "memory_snapshot":
                return "Captures memory counters snapshot and optionally writes it to JSON.";
            case "memory_diff":
                return "Computes memory counter deltas between two captured snapshots.";
            case "refresh":
                return "Refreshes AssetDatabase; optionally requests compilation.";
            case "capture_game_view":
                return "Captures current Game view into PNG file.";
            case "get_console":
                return "Reads Unity console entries with filters.";
            case "clear_console":
                return "Clears Unity editor console.";
            case "run_tests":
                return "Starts an EditMode or PlayMode test run and returns a job id. Returns compilation_failed if scripts failed to compile. Performance tests remain disabled unless includePerformanceTests=true.";
            case "run_tests_filtered":
                return "Starts a filtered EditMode or PlayMode test run. Returns compilation_failed if scripts failed to compile. Performance tests remain disabled unless includePerformanceTests=true.";
            case "get_test_job":
                return "Gets async test job status snapshot.";
            case "build_player":
                return "Builds a player for the requested (or active) supported target and returns a build summary.";
            case "build_status":
                return "Returns current and last player-build status snapshot.";
            case "open_test_results":
                return "Opens latest test results XML file (or explicit path).";
            case "scene_load":
                return "Loads a scene by path.";
            case "scene_create":
                return "Creates a new scene asset.";
            case "scene_validate":
                return "Validates an open scene for common structural issues (e.g., missing scripts).";
            case "open_scene":
                return "Alias of scene_load; loads a scene by path.";
            case "scene_save":
                return "Saves active scene or to provided path.";
            case "save_scene":
                return "Alias of scene_save; saves active scene or to provided path.";
            case "scene_get_data":
                return "Returns root-object summary for an open scene (or active scene).";
            case "scene_hierarchy":
                return "Returns paginated hierarchy from active scene.";
            case "scene_list_opened":
                return "Lists opened scenes with active/dirty state.";
            case "scene_set_active":
                return "Sets active scene from currently opened scenes.";
            case "scene_unload":
                return "Unloads an opened additive scene.";
            case "find_gameobjects":
                return "Searches scene objects by name/tag/component/path.";
            case "component_get":
                return "Returns serialized snapshot for one component on a scene object.";
            case "component_list":
                return "Lists available Unity Component types.";
            case "list_gameobjects":
                return "Lists scene objects with optional detailed entries and pagination.";
            case "gameobject_duplicate":
                return "Duplicates a scene GameObject.";
            case "get_gameobject":
                return "Returns transform/component summary for one object path.";
            case "get_gameobject_full":
                return "Returns detailed serialized component snapshots for one scene object path.";
            case "assets_find":
                return "Finds assets using AssetDatabase search query.";
            case "assets_create":
                return "Creates a text-based asset file under Assets/.";
            case "assets_material_create":
                return "Creates a Material asset.";
            case "assets_shader_list_all":
                return "Lists available shaders in project and loaded built-ins.";
            case "assets_get_data":
                return "Returns metadata and optional dependencies for one asset path.";
            case "assets_create_folder":
                return "Creates an Assets/ folder.";
            case "assets_copy":
                return "Copies an Assets/ asset to another path.";
            case "assets_move":
                return "Moves/renames an Assets/ asset.";
            case "assets_delete":
                return "Deletes an Assets/ asset or folder.";
            case "find_asset_references":
                return "Traverses dependencies and referencers for one asset path.";
            case "editor_selection_get":
                return "Returns current Unity editor selection snapshot.";
            case "editor_selection_set":
                return "Sets current Unity editor selection from scene paths and/or asset paths.";
            case "create_gameobject":
                return "Creates a GameObject in active scene.";
            case "create_prefab":
                return "Creates prefab asset from scene GameObject path.";
            case "create_prefab_variant":
                return "Creates prefab variant asset from existing prefab asset.";
            case "instantiate_prefab_in_scene":
                return "Instantiates a prefab into active scene.";
            case "delete_gameobject":
                return "Deletes a scene GameObject by path.";
            case "rename_gameobject":
                return "Renames a scene GameObject by path.";
            case "parent_gameobject":
                return "Reparents a scene GameObject to a new parent path.";
            case "set_layer":
                return "Sets a scene GameObject layer by name or index.";
            case "set_tag":
                return "Sets a scene GameObject tag.";
            case "tags_layers_list":
                return "Lists available Unity tags and layers.";
            case "set_transform":
                return "Sets transform values on scene object.";
            case "manage_component":
                return "Adds/removes/sets properties on scene object components.";
            case "prefab_hierarchy":
                return "Returns paginated hierarchy from prefab contents.";
            case "prefab_get_gameobject":
                return "Returns transform/component summary for one prefab object path.";
            case "prefab_set_transform":
                return "Sets transform values on prefab object.";
            case "prefab_manage_component":
                return "Adds/removes/sets properties on prefab object components.";
            case "prefab_create_object":
                return "Creates a child object inside prefab contents and saves the prefab.";
            case "prefab_delete_object":
                return "Deletes a prefab object by path and saves the prefab.";
            default:
                return "UnityMCP command.";
        }
    }

    private static void HandleToolsCall(UnityMcpHttpContext context, JToken idToken, JObject parameters, long startedUnixMs)
    {
        string toolName = parameters.Value<string>("name") ?? string.Empty;
        if (string.IsNullOrWhiteSpace(toolName))
        {
            WriteJsonRpcError(context, idToken, -32602, "tools/call requires params.name.");
            return;
        }

        if (!McpCommandToolSet.Contains(toolName))
        {
            WriteJsonRpcError(context, idToken, -32602, $"Unknown tool '{toolName}'.");
            return;
        }

        JObject arguments = ExtractArguments(parameters);
        SimpleUnityMcpRequest request = BuildSimpleRequestForToolCall(context, toolName, arguments, idToken);
        SimpleUnityMcpResponse response = ExecuteSimpleRequest(request, out int statusCode, out bool idempotentReplay);
        WriteJournalEntry(request, response, statusCode, startedUnixMs, idempotentReplay);

        WriteJsonRpcResult(context, idToken, BuildToolCallResult(response));
    }

    private static JObject ExtractArguments(JObject parameters)
    {
        JToken argumentsToken = parameters["arguments"];
        if (argumentsToken is JObject argumentsObject)
        {
            return argumentsObject;
        }

        if (argumentsToken != null && argumentsToken.Type == JTokenType.String)
        {
            try
            {
                return JObject.Parse(argumentsToken.Value<string>());
            }
            catch
            {
                // Fall back to empty arguments.
            }
        }

        return new JObject();
    }

    private static SimpleUnityMcpRequest BuildSimpleRequestForToolCall(UnityMcpHttpContext context, string toolName, JObject arguments, JToken idToken)
    {
        SimpleUnityMcpRequest request = new SimpleUnityMcpRequest
        {
            command = NormalizeCommandKey(toolName),
            requestId = ReadStringArg(arguments, "requestId", $"mcp-{Guid.NewGuid():N}"),
            authToken = ResolveAuthTokenForMcp(arguments, context),
            idempotencyKey = ReadStringArg(arguments, "idempotencyKey", string.Empty),
            confirmWrite = ReadBoolArg(arguments, "confirmWrite", false),
            dryRun = ReadBoolArg(arguments, "dryRun", false),
            compile = ReadBoolArg(arguments, "compile", false),
            waitForReady = ReadBoolArg(arguments, "waitForReady", false),
            timeoutMs = ReadIntArg(arguments, "timeoutMs", 0),
            mode = ReadStringArg(arguments, "mode", string.Empty),
            playModeConfig = ReadStringArg(arguments, "playModeConfig", string.Empty),
            sequenceId = ReadStringArg(arguments, "sequenceId", string.Empty),
            inputSequence = ReadStringArg(arguments, "inputSequence", string.Empty),
            repeatCount = ReadIntArg(arguments, "repeatCount", 0),
            includePerformanceTests = ReadBoolArg(arguments, "includePerformanceTests", false),
            jobId = ReadStringArg(arguments, "jobId", string.Empty),
            testFilter = ReadStringArg(arguments, "testFilter", string.Empty),
            testNames = ReadStringArg(arguments, "testNames", string.Empty),
            groupNames = ReadStringArg(arguments, "groupNames", string.Empty),
            categoryNames = ReadStringArg(arguments, "categoryNames", string.Empty),
            assemblyNames = ReadStringArg(arguments, "assemblyNames", string.Empty),
            count = ReadIntArg(arguments, "count", 0),
            logTypes = ReadStringArg(arguments, "logTypes", string.Empty),
            includeStacktrace = ReadBoolArg(arguments, "includeStacktrace", false),
            filterText = ReadStringArg(arguments, "filterText", string.Empty),
            scenePath = ReadStringArg(arguments, "scenePath", string.Empty),
            prefabPath = ReadStringArg(arguments, "prefabPath", string.Empty),
            parentPath = ReadStringArg(arguments, "parentPath", string.Empty),
            name = ReadStringArg(arguments, "name", string.Empty),
            primitiveType = ReadStringArg(arguments, "primitiveType", string.Empty),
            includeInactive = ReadBoolArg(arguments, "includeInactive", false),
            maxCount = ReadIntArg(arguments, "maxCount", 0),
            searchTerm = ReadStringArg(arguments, "searchTerm", string.Empty),
            searchMethod = ReadStringArg(arguments, "searchMethod", string.Empty),
            targetPath = ReadStringArg(arguments, "targetPath", string.Empty),
            pathsCsv = ReadStringArg(arguments, "pathsCsv", string.Empty),
            worldSpace = ReadBoolArg(arguments, "worldSpace", false),
            position = ReadStringArg(arguments, "position", string.Empty),
            rotation = ReadStringArg(arguments, "rotation", string.Empty),
            scale = ReadStringArg(arguments, "scale", string.Empty),
            action = ReadStringArg(arguments, "action", string.Empty),
            componentType = ReadStringArg(arguments, "componentType", string.Empty),
            propertyName = ReadStringArg(arguments, "propertyName", string.Empty),
            value = ReadStringArg(arguments, "value", string.Empty),
            layer = ReadStringArg(arguments, "layer", string.Empty),
            tagName = ReadStringArg(arguments, "tagName", string.Empty),
            outputPath = ReadStringArg(arguments, "outputPath", string.Empty),
            superSize = ReadIntArg(arguments, "superSize", 0),
            buildTarget = ReadStringArg(arguments, "buildTarget", string.Empty),
            buildScenes = ReadStringArg(arguments, "buildScenes", string.Empty),
            developmentBuild = ReadBoolArg(arguments, "developmentBuild", false),
            allowDebugging = ReadBoolArg(arguments, "allowDebugging", false),
            cleanBuild = ReadBoolArg(arguments, "cleanBuild", false),
            assetPath = ReadStringArg(arguments, "assetPath", string.Empty),
            content = ReadStringArg(arguments, "content", string.Empty),
            overwrite = ReadBoolArg(arguments, "overwrite", false),
            shaderName = ReadStringArg(arguments, "shaderName", string.Empty),
            joinCode = ReadStringArg(arguments, "joinCode", string.Empty),
            recursive = ReadBoolArg(arguments, "recursive", false),
            includePackages = ReadBoolArg(arguments, "includePackages", false),
            includeDependencies = ReadBoolArg(arguments, "includeDependencies", false),
            cursor = ReadIntArg(arguments, "cursor", 0),
            pageSize = ReadIntArg(arguments, "pageSize", 0),
            captureId = ReadStringArg(arguments, "captureId", string.Empty),
            sampleIndex = ReadIntArg(arguments, "sampleIndex", -1),
            frameIndex = ReadIntArg(arguments, "frameIndex", -1),
            threadIndex = ReadIntArg(arguments, "threadIndex", -1),
            depth = ReadIntArg(arguments, "depth", 0),
            baseSnapshotId = ReadStringArg(arguments, "baseSnapshotId", string.Empty),
            targetSnapshotId = ReadStringArg(arguments, "targetSnapshotId", string.Empty)
        };

        if (string.IsNullOrWhiteSpace(request.requestId) && idToken != null)
        {
            request.requestId = idToken.ToString(Formatting.None);
        }

        return request;
    }

    private static string ResolveAuthTokenForMcp(JObject arguments, UnityMcpHttpContext context)
    {
        string explicitToken = ReadStringArg(arguments, "authToken", string.Empty);
        if (!string.IsNullOrWhiteSpace(explicitToken))
        {
            return explicitToken;
        }

        string headerToken = context.Request.Headers["X-UnityMcp-AuthToken"];
        if (!string.IsNullOrWhiteSpace(headerToken))
        {
            return headerToken.Trim();
        }

        string authorization = context.Request.Headers["Authorization"];
        if (!string.IsNullOrWhiteSpace(authorization) &&
            authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return authorization.Substring("Bearer ".Length).Trim();
        }

        return string.Empty;
    }

    private static JObject BuildToolCallResult(SimpleUnityMcpResponse response)
    {
        if (response == null)
        {
            return new JObject
            {
                ["isError"] = true,
                ["content"] = new JArray
                {
                    new JObject
                    {
                        ["type"] = "text",
                        ["text"] = "UnityMCP internal error: null tool response."
                    }
                }
            };
        }

        if (!response.success)
        {
            string errorText = string.IsNullOrWhiteSpace(response.errorCode)
                ? response.error
                : $"[{response.errorCode}] {response.error}";

            return new JObject
            {
                ["isError"] = true,
                ["content"] = new JArray
                {
                    new JObject
                    {
                        ["type"] = "text",
                        ["text"] = string.IsNullOrWhiteSpace(errorText) ? "Unknown error." : errorText
                    }
                }
            };
        }

        string textPayload = string.IsNullOrWhiteSpace(response.dataJson) ? "{}" : response.dataJson;
        JObject result = new JObject
        {
            ["content"] = new JArray
            {
                new JObject
                {
                    ["type"] = "text",
                    ["text"] = textPayload
                }
            }
        };

        if (!string.IsNullOrWhiteSpace(response.dataJson))
        {
            try
            {
                result["structuredContent"] = JToken.Parse(response.dataJson);
            }
            catch
            {
                // Keep text-only content if dataJson is not parseable as JSON token.
            }
        }

        return result;
    }

    private static JObject BuildResourcesListResult()
    {
        JArray resources = new JArray
        {
            new JObject
            {
                ["uri"] = McpStatusResourceUri,
                ["name"] = "unitymcp_status",
                ["description"] = "Current UnityMCP runtime status snapshot.",
                ["mimeType"] = "application/json"
            },
            new JObject
            {
                ["uri"] = McpCommandsResourceUri,
                ["name"] = "unitymcp_commands",
                ["description"] = "List of exposed command-backed MCP tools.",
                ["mimeType"] = "application/json"
            },
            new JObject
            {
                ["uri"] = $"{McpJournalTailResourceUri}?lines={McpJournalTailDefaultLines}",
                ["name"] = "unitymcp_journal_tail",
                ["description"] = $"Recent request-journal tail (supports optional lines query; max {McpJournalTailMaxLines}).",
                ["mimeType"] = "application/json"
            }
        };

        return new JObject
        {
            ["resources"] = resources
        };
    }

    private static void HandleResourcesRead(UnityMcpHttpContext context, JToken idToken, JObject parameters)
    {
        string uri = parameters.Value<string>("uri") ?? string.Empty;
        if (string.IsNullOrWhiteSpace(uri))
        {
            WriteJsonRpcError(context, idToken, -32602, "resources/read requires params.uri.");
            return;
        }

        JObject contentObject = BuildResourceContent(uri.Trim());
        if (contentObject == null)
        {
            WriteJsonRpcError(context, idToken, -32001, $"Resource not found: {uri}");
            return;
        }

        WriteJsonRpcResult(context, idToken, new JObject
        {
            ["contents"] = new JArray { contentObject }
        });
    }

    private static JObject BuildResourceContent(string uri)
    {
        if (uri.Equals(McpStatusResourceUri, StringComparison.OrdinalIgnoreCase))
        {
            UnityMcpStatusSnapshot snapshot = GetStatusSnapshot();
            return new JObject
            {
                ["uri"] = McpStatusResourceUri,
                ["mimeType"] = "application/json",
                ["text"] = JsonConvert.SerializeObject(snapshot, Formatting.Indented)
            };
        }

        if (uri.Equals(McpCommandsResourceUri, StringComparison.OrdinalIgnoreCase))
        {
            return new JObject
            {
                ["uri"] = McpCommandsResourceUri,
                ["mimeType"] = "application/json",
                ["text"] = JsonConvert.SerializeObject(new
                {
                    tools = McpCommandTools,
                    version = ServerVersion
                }, Formatting.Indented)
            };
        }

        if (uri.StartsWith(McpJournalTailResourceUri, StringComparison.OrdinalIgnoreCase))
        {
            return BuildJournalTailResourceContent(uri);
        }

        return null;
    }

    private static JObject BuildJournalTailResourceContent(string uri)
    {
        int requestedLines = ParseJournalTailLineCount(uri);
        string journalPath = GetJournalFilePath();
        string[] tailLines = ReadTailLines(journalPath, requestedLines);
        string text = JsonConvert.SerializeObject(new
        {
            journalPath = journalPath,
            journalEnabled = journalEnabled,
            exists = File.Exists(journalPath),
            linesRequested = requestedLines,
            linesReturned = tailLines.Length,
            entries = tailLines
        }, Formatting.Indented);

        return new JObject
        {
            ["uri"] = uri,
            ["mimeType"] = "application/json",
            ["text"] = text
        };
    }

    private static int ParseJournalTailLineCount(string uri)
    {
        if (string.IsNullOrWhiteSpace(uri))
        {
            return McpJournalTailDefaultLines;
        }

        int questionIndex = uri.IndexOf('?');
        if (questionIndex < 0 || questionIndex >= uri.Length - 1)
        {
            return McpJournalTailDefaultLines;
        }

        string query = uri.Substring(questionIndex + 1);
        string[] tokens = query.Split(new[] { '&' }, StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < tokens.Length; i++)
        {
            string[] pair = tokens[i].Split(new[] { '=' }, 2);
            if (pair.Length != 2)
            {
                continue;
            }

            if (!pair[0].Trim().Equals("lines", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!int.TryParse(pair[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
            {
                break;
            }

            if (parsed < 1)
            {
                return 1;
            }

            if (parsed > McpJournalTailMaxLines)
            {
                return McpJournalTailMaxLines;
            }

            return parsed;
        }

        return McpJournalTailDefaultLines;
    }

    private static string[] ReadTailLines(string path, int maxLines)
    {
        if (maxLines <= 0 || string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return new string[0];
        }

        Queue<string> queue = new Queue<string>(maxLines);
        try
        {
            using (StreamReader reader = new StreamReader(path))
            {
                while (!reader.EndOfStream)
                {
                    string line = reader.ReadLine();
                    if (line == null)
                    {
                        continue;
                    }

                    queue.Enqueue(line);
                    if (queue.Count > maxLines)
                    {
                        queue.Dequeue();
                    }
                }
            }
        }
        catch
        {
            return new string[0];
        }

        return queue.ToArray();
    }

    private static string ReadStringArg(JObject source, string name, string defaultValue)
    {
        if (TryGetValueIgnoreCase(source, name, out JToken token))
        {
            if (token == null || token.Type == JTokenType.Null)
            {
                return defaultValue;
            }

            if (token.Type == JTokenType.String)
            {
                return token.Value<string>() ?? defaultValue;
            }

            return token.ToString(Formatting.None);
        }

        return defaultValue;
    }

    private static bool ReadBoolArg(JObject source, string name, bool defaultValue)
    {
        if (!TryGetValueIgnoreCase(source, name, out JToken token) || token == null || token.Type == JTokenType.Null)
        {
            return defaultValue;
        }

        if (token.Type == JTokenType.Boolean)
        {
            return token.Value<bool>();
        }

        if (token.Type == JTokenType.Integer || token.Type == JTokenType.Float)
        {
            return Math.Abs(token.Value<double>()) > double.Epsilon;
        }

        string value = token.ToString().Trim();
        if (bool.TryParse(value, out bool parsed))
        {
            return parsed;
        }

        if (string.Equals(value, "1", StringComparison.Ordinal))
        {
            return true;
        }

        if (string.Equals(value, "0", StringComparison.Ordinal))
        {
            return false;
        }

        return defaultValue;
    }

    private static int ReadIntArg(JObject source, string name, int defaultValue)
    {
        if (!TryGetValueIgnoreCase(source, name, out JToken token) || token == null || token.Type == JTokenType.Null)
        {
            return defaultValue;
        }

        if (token.Type == JTokenType.Integer)
        {
            return token.Value<int>();
        }

        if (token.Type == JTokenType.Float)
        {
            return (int)Math.Round(token.Value<double>(), MidpointRounding.AwayFromZero);
        }

        if (int.TryParse(token.ToString().Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
        {
            return parsed;
        }

        return defaultValue;
    }

    private static bool TryGetValueIgnoreCase(JObject source, string name, out JToken value)
    {
        value = null;
        if (source == null || string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        foreach (JProperty property in source.Properties())
        {
            if (!property.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            value = property.Value;
            return true;
        }

        return false;
    }

    private static void WriteJsonRpcResult(UnityMcpHttpContext context, JToken id, JObject result)
    {
        JObject payload = new JObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id == null ? JValue.CreateNull() : id.DeepClone(),
            ["result"] = result ?? new JObject()
        };

        WriteJsonRpcPayload(context, payload, 200);
    }

    private static void WriteJsonRpcError(UnityMcpHttpContext context, JToken id, int code, string message)
    {
        JObject payload = new JObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id == null ? JValue.CreateNull() : id.DeepClone(),
            ["error"] = new JObject
            {
                ["code"] = code,
                ["message"] = string.IsNullOrWhiteSpace(message) ? "Unknown error." : message
            }
        };

        WriteJsonRpcPayload(context, payload, 200);
    }

    private static void WriteJsonRpcPayload(UnityMcpHttpContext context, JObject payload, int statusCode)
    {
        context.Response.Headers["mcp-session-id"] = McpSessionId;
        WriteRawResponse(context, payload.ToString(Formatting.None), statusCode, "application/json");
    }
}
