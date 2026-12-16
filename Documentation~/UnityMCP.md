# UnityMCP (Universal Package, v0.23.0)

UnityMCP is a reusable Unity 6 Editor MCP server intended for local development stability.
This repository is a Unity Package Manager package and can be installed in Unity projects
without compiling against the host project's gameplay code.

## Scope

- Local only (`127.0.0.1`)
- Unity Editor only
- One server per Unity Editor process
- MCP JSON-RPC over HTTP (`POST`) plus legacy command JSON endpoint (same URL)

## Current Implementation

- UPM-compatible package manifest: `package.json`
- Editor assembly: `Editor/UnityMCP.Editor.asmdef`
- Script: `Editor/UnityMCPServer.Core.cs` (+ partial files)
- Editor control window: `Editor/UnityMCPControlWindow.cs`
- Default endpoint: `http://127.0.0.1:8090/`
- Optional zero-dependency Node.js stdio/HTTP proxy: `Proxy~/index.js`
- On Windows, a hidden PowerShell broker owns the stable public endpoint while each reloadable Unity domain publishes an ephemeral loopback backend under `Library/UnityMCP`.
- On non-Windows Editors, the MCP server binds the configured loopback endpoint directly.
- Project-local port and auto-start settings are stored in `ProjectSettings/UnityMCPSettings.asset`.
- Auto-start on domain load (`[InitializeOnLoad]`) when enabled
- Backend stop and broker handoff on domain reload; broker exit is tied to the main Unity process.
- Optional host-project/NGO integrations use runtime discovery; the core assembly does not reference `Assembly-CSharp` or `Unity.Netcode`.
- MCP compatibility layer:
  - `initialize`
  - `tools/list`
  - `tools/call`
  - `resources/list`
  - `resources/templates/list`
  - `resources/read`
  - `prompts/list` (empty)
  - `logging/setLevel` (no-op success)
- Threading safety: listener-thread MCP handlers avoid direct `EditorPrefs` access; auth/policy/journal values are refreshed on Unity main thread and served from cache when needed.
- Menu controls:
  - `Tools/Unity MCP/Control Window`
  - `Tools/Unity MCP/Start`
  - `Tools/Unity MCP/Stop`
  - `Tools/Unity MCP/Status`

## Install In Another Unity Project

See the repository `README.md` for the complete setup. The short path is:

1. Add `https://github.com/zloybest/UnityMCP.git#v0.23.0`
   through Unity Package Manager, or copy the complete directory to `Packages/com.zloybest.unitymcp`.
2. Open `Tools > Unity MCP > Control Window`, choose a free port, and restart the server.
3. Register it directly with Codex:

   `codex mcp add UnityMCP --url http://127.0.0.1:8090/`

Use a different MCP name and port for every Unity project that may be open concurrently.

## Direct HTTP Or Stdio Proxy

Direct Streamable HTTP is the smallest setup and has the least overhead:

```toml
[mcp_servers.UnityMCP]
url = "http://127.0.0.1:8090/"
startup_timeout_sec = 10.0
tool_timeout_sec = 180.0
```

Use the optional stdio proxy when an MCP client needs additional protection from requests
that overlap compilation or a Unity domain reload. The proxy stays attached to the client,
serializes its newline-delimited JSON-RPC requests, preserves the upstream MCP session ID,
retries temporary connection failures, HTTP 502/503/504, and Unity's empty reload
response, and translates JSON or SSE responses back to stdio.

Requirements and setup:

1. Install Node.js 18 or newer. The proxy has no third-party dependencies.
2. Clone `https://github.com/zloybest/UnityMCP` to a stable path. Do not configure a path
   under `Library/PackageCache`, because Unity can change that directory on package updates.
3. Configure the client to launch `Proxy~/index.js --stdio`:

```toml
[mcp_servers.UnityMCP]
command = "node"
args = ['C:\path\to\UnityMCP\Proxy~\index.js', "--stdio"]
startup_timeout_sec = 10.0
tool_timeout_sec = 180.0
```

For a UnityMCP endpoint on a non-default port:

```toml
[mcp_servers.UnityMCP.env]
TARGET_URL = "http://127.0.0.1:8092/"
```

The equivalent Codex command is:

```powershell
codex mcp add UnityMCP -- node "C:\path\to\UnityMCP\Proxy~\index.js" --stdio
```

For a non-default port, place `--env TARGET_URL=http://127.0.0.1:8092/` before the `--`
separator. Restart the MCP client or start a new session after changing configuration,
then call `ping`.

The proxy defaults to five attempts, three seconds apart, with a 15-second timeout per
attempt. Configure `MAX_RETRIES`, `RETRY_DELAY_MS`, and `UPSTREAM_TIMEOUT_MS` in the MCP
server environment when different timing is needed. If UnityMCP authentication is enabled,
set `UNITYMCP_AUTH_TOKEN` in that environment. Proxy diagnostics are written beside the
script under `Proxy~/logs`; bodies are excluded by default. The complete proxy reference is
in [`Proxy~/README.md`](../Proxy~/README.md).

Migration from the former standalone proxy:

- Rename `[mcp_servers.KebabMCP]` to `[mcp_servers.UnityMCP]`.
- Replace the old `KebabProxy\index.js` path with `UnityMCP\Proxy~\index.js`.
- Remove the old proxy's npm-install step; the integrated proxy uses only Node.js built-ins.

## MCP JSON-RPC Notes

- `tools/list` exposes one tool per legacy command name.
- `tools/call` forwards to the same command handlers used by legacy JSON requests.
- Tool call success returns `content[0].text` with JSON payload and `structuredContent` when payload parses as JSON.
- Tool call failures return `isError=true` with command error code/message text.
- Input schemas are command-specific with typed properties, required field lists, and `additionalProperties=false`.
- `resources/list` currently exposes:
  - `unitymcp://status`
  - `unitymcp://commands`
  - `unitymcp://journal-tail?lines=80` (bounded tail view of `Logs/UnityMcpRequests.log`)

## Legacy Request Schema (MVP)

```json
{
  "command": "ping | get_editor_state | play_state | play_start | play_stop | play_pause | play_step | input_sequence_start | input_sequence_status | input_sequence_cancel | devtools_toggle_f3 | devtools_toggle_f4 | net_start_host | net_start_client | net_shutdown | net_status | net_list_spawned_objects | net_metrics_snapshot | profiler_capture_start | profiler_capture_stop | profiler_worst_cpu_frames | profiler_worst_gc_frames | memory_snapshot | memory_diff | refresh | capture_game_view | get_console | clear_console | run_tests | run_tests_filtered | get_test_job | build_player | build_status | open_test_results | scene_load | scene_create | scene_validate | open_scene | scene_save | save_scene | scene_get_data | scene_hierarchy | scene_list_opened | scene_set_active | scene_unload | find_gameobjects | component_get | component_list | list_gameobjects | gameobject_duplicate | get_gameobject | get_gameobject_full | assets_find | assets_create | assets_material_create | assets_shader_list_all | assets_get_data | assets_create_folder | assets_copy | assets_move | assets_delete | find_asset_references | editor_selection_get | editor_selection_set | create_gameobject | create_prefab | create_prefab_variant | instantiate_prefab_in_scene | delete_gameobject | rename_gameobject | parent_gameobject | set_layer | set_tag | tags_layers_list | set_transform | manage_component | prefab_hierarchy | prefab_get_gameobject | prefab_set_transform | prefab_manage_component | prefab_create_object | prefab_delete_object",
  "requestId": "optional-client-id",
  "authToken": "optional-if-server-token-configured",
  "idempotencyKey": "optional-unique-key-per-logical-operation",
  "confirmWrite": false,
  "dryRun": false,
  "compile": false,
  "waitForReady": false,
  "timeoutMs": 15000,
  "mode": "EditMode | PlayMode",
  "playModeConfig": "optional Play Mode Framework asset path or exact asset name",
  "jobId": "test-job-id",
  "testFilter": "optional regex group filter",
  "testNames": "optional csv full test names",
  "groupNames": "optional csv regex group filters",
  "categoryNames": "optional csv category filters",
  "assemblyNames": "optional csv test assembly names",
  "count": 100,
  "logTypes": "error,warning,log",
  "includeStacktrace": false,
  "filterText": "optional substring",
  "scenePath": "Assets/Scenes/SampleScene.unity",
  "prefabPath": "Assets/Prefabs/PlayerCharacter.prefab",
  "parentPath": "Root/Child",
  "name": "NewObject",
  "primitiveType": "Cube",
  "includeInactive": false,
  "maxCount": 200,
  "searchTerm": "Player",
  "searchMethod": "name | tag | component | path",
  "targetPath": "Root/Child",
  "pathsCsv": "Root/Player,Assets/Prefabs/Player.prefab",
  "worldSpace": false,
  "position": "x,y,z",
  "rotation": "x,y,z",
  "scale": "x,y,z",
  "action": "add | remove | set_property",
  "componentType": "Rigidbody",
  "propertyName": "mass",
  "value": "2.5",
  "layer": "Default",
  "tagName": "Untagged",
  "outputPath": "Assets/Prefabs/NewPrefab.prefab",
  "superSize": 1,
  "buildTarget": "StandaloneWindows64",
  "buildScenes": "Assets/Scenes/SampleScene.unity,Assets/Scenes/Other.unity",
  "developmentBuild": false,
  "allowDebugging": false,
  "cleanBuild": false,
  "assetPath": "Assets/Prefabs/PlayerCharacter.prefab",
  "joinCode": "ABCD123",
  "recursive": true,
  "includePackages": false,
  "includeDependencies": false,
  "cursor": 0,
  "pageSize": 200,
  "captureId": "optional profiler capture id",
  "baseSnapshotId": "optional memory diff baseline snapshot id",
  "targetSnapshotId": "optional memory diff target snapshot id"
}
```

Notes:
- `compile` and `waitForReady` are used only by `refresh`.
- `authToken` is required only when local auth token is configured in Unity Editor prefs key `UnityMCP.AuthToken`.
- `idempotencyKey` enables replay-safe request deduplication for 10 minutes.
- `confirmWrite=true` is required for mutating commands when mutation policy is `ConfirmWrite`.
- `dryRun=true` is accepted for mutating commands and returns a simulated success response without applying changes.
- Dry-run payload includes optional operation preview details (`plannedOperation`, `estimatedAffectedPaths`, `previewJson`).
- `timeoutMs` is clamped to `1000..180000` ms on server dispatch.
- `waitForReady` is accepted but currently informational only (no blocking wait loop yet).
- `mode` is used by `run_tests`, `run_tests_filtered`, and `play_pause`. The opt-in `DeterministicPerformanceSuiteTests` fixture is a Play Mode test; performance-targeted requests must use `mode=PlayMode`.
- `includePerformanceTests=true` opts the deterministic performance suite into a test run. It remains disabled by default, and UnityMCP rejects targeted performance filters when the flag is false or the requested mode is Edit Mode.
- `jobId` is used by `get_test_job`.
- `testFilter`, `testNames`, `groupNames`, `categoryNames`, `assemblyNames` are used by `run_tests_filtered`.
- `joinCode` is used by `net_start_client` as optional relay join-code override.
- `captureId` is used by `profiler_worst_cpu_frames` and `profiler_worst_gc_frames`.
- `baseSnapshotId` and `targetSnapshotId` are used by `memory_diff`.
- `count`, `logTypes`, `includeStacktrace`, `filterText` are used by `get_console`.
- `count` is also used by `profiler_worst_cpu_frames` and `profiler_worst_gc_frames`.
- `scenePath` is used by scene load/save plus opened-scene commands (`scene_set_active`, `scene_unload`).
- `parentPath`, `name`, `primitiveType` are used by `create_gameobject`, `instantiate_prefab_in_scene`, and `prefab_create_object`.
- `includeInactive`, `maxCount` are used by hierarchy/find/get path operations.
- `maxCount` is also used by `profiler_capture_start` as capture ring-buffer size.
- `searchTerm`, `searchMethod` are used by `find_gameobjects`; `searchTerm` also filters `list_gameobjects`.
- `componentType` is used by `component_get`.
- `targetPath` is used by `get_gameobject`, `get_gameobject_full`, `create_prefab`, `delete_gameobject`, `rename_gameobject`, `parent_gameobject`, `set_layer`, `set_tag`, `set_transform`, and `manage_component`.
- `pathsCsv` is used by `editor_selection_set` for additional comma-separated scene/asset targets.
- `prefabPath` is used by prefab commands plus `instantiate_prefab_in_scene` and `create_prefab_variant`.
- `position`, `rotation`, `scale`, `worldSpace` are used by `set_transform`.
- `action`, `componentType`, `propertyName`, `value` are used by `manage_component`.
- `layer` is used by `set_layer`.
- `tagName` is used by `set_tag`.
- `outputPath` is used by `capture_game_view`, `create_prefab`, and `create_prefab_variant`.
- `outputPath` is also used by `build_player`, `open_test_results`, `assets_copy`, and `assets_move`.
- `superSize` is used by `capture_game_view`.
- `buildTarget`, `buildScenes`, `developmentBuild`, `allowDebugging`, `cleanBuild` are used by `build_player`.
- `assetPath`, `recursive`, `includePackages` are used by `find_asset_references`; `assetPath` is also used by `assets_create`, `assets_copy`, `assets_move`, and `assets_delete`.
- `assetPath` and `includeDependencies` are used by `assets_get_data`.
- `content` and `overwrite` are used by `assets_create`.
- `shaderName` and `overwrite` are used by `assets_material_create`.
- `cursor`, `pageSize` provide pagination for `scene_hierarchy`, `find_gameobjects`, and `list_gameobjects`.

## Legacy Response Schema (MVP)

```json
{
  "success": true,
  "requestId": "optional-client-id",
  "error": "",
  "errorCode": "",
  "dataJson": "{\"message\":\"pong\"}",
  "serverVersion": "0.23.0"
}
```

`dataJson` is a JSON string payload with command-specific fields.

## Commands

1. `ping`
   - Returns `pong`, UTC timestamp, and server version.
2. `get_editor_state`
   - Returns editor runtime state (`isPlaying`, `isCompiling`, `isUpdating`, `scriptCompilationFailed`, active scene, selection count).
   - Check `scriptCompilationFailed` after compilation and import finish. A failed compile can leave Unity idle with the previous assemblies still loaded.
3. `play_state`
   - Returns current play mode state (`isPlaying`, `isPaused`, compile/update flags, transition flag).
4. `play_start`
   - With no `playModeConfig`, requests the existing default solo play mode.
   - With `playModeConfig`, selects and starts that Unity Play Mode Framework configuration. This supports Multiplayer Play Mode scenario assets, for example `Assets/Settings/PlayMode/Game.asset` or exact name `Game`.
   - The response reports `usedPlayModeFramework`, `playModeConfigPath`, and `playModeConfigName`.
5. `play_stop`
   - Requests Unity editor to exit play mode. Active Play Mode Framework scenarios are stopped through the framework so their additional players are also shut down.
6. `play_pause`
   - Toggles or sets pause state (`mode=toggle|pause|resume`).
7. `play_step`
   - Steps one frame when editor is in paused play mode.
8. `input_sequence_start`
   - Starts asynchronous scripted input sequence playback in play mode.
   - Script format example: `tap keyboard/f3; wait_frames 1; tap keyboard/f4`.
9. `input_sequence_status`
   - Returns status/progress for a sequence id from `input_sequence_start`.
10. `input_sequence_cancel`
   - Cancels an active input sequence.
11. `devtools_toggle_f3`
   - Toggles DevTools F3 mouse override directly (play mode only).
12. `devtools_toggle_f4`
   - Toggles DevTools F4 balance panel directly (play mode only).
13. `net_start_host`
   - Uses an optional project session manager when compatible, otherwise calls NGO `NetworkManager.StartHost()` when NGO is installed.
11. `net_start_client`
   - Uses an optional project session manager when compatible, otherwise calls NGO `NetworkManager.StartClient()` when NGO is installed.
   - Optional `joinCode` overrides the current relay join code before connect.
12. `net_shutdown`
   - Requests `NetworkManager.Shutdown()` when session is active.
13. `net_status`
   - Returns network runtime state (listening role, peers, transport type, relay join code snapshot).
14. `net_list_spawned_objects`
   - Lists currently spawned `NetworkObject` entries (id/owner/player-flag/name/path), bounded by `maxCount`.
15. `net_metrics_snapshot`
   - Returns lightweight network metrics snapshot (RTT to server for clients + per-client RTT values).
14. `profiler_capture_start`
   - Starts lightweight editor profiling capture (frame-time + GC/memory counters) with ring-buffer size from `maxCount` (default `1200`).
15. `profiler_capture_stop`
   - Stops active profiler capture and returns sample count/duration summary.
16. `profiler_worst_cpu_frames`
   - Returns worst sampled CPU frames from active/last capture (`count` bounded, optional `captureId` validation).
17. `profiler_worst_gc_frames`
   - Returns worst sampled GC-pressure frames from active/last capture (`count` bounded, optional `captureId` validation).
18. `memory_snapshot`
   - Captures memory counters (`Profiler` + GC collection counts) and optionally writes snapshot JSON to `outputPath`.
19. `memory_diff`
   - Computes memory-counter deltas between two snapshots (`baseSnapshotId` and `targetSnapshotId`, with latest defaults).
20. `refresh`
   - Calls `AssetDatabase.Refresh()`.
   - Optionally requests script compilation when `compile=true`.
21. `capture_game_view`
   - Captures Game view screenshot to `outputPath` (`.png`), optional `superSize` multiplier.
22. `get_console`
   - Returns entries newest first. `count` limits the number of matches. Set `includeStacktrace` to include call stacks.
   - `logTypes` accepts a comma-separated list of `log`, `warning`, and `error`. Omit it for all three. `info` selects logs. `assert` and `exception` each select the entire error category.
   - Each entry's `type` and the `logTypes` filter use the same Unity Console severity flags, including compiler and asset import diagnostics. Message text and stack trace flags never change severity. `filterText` performs a case-insensitive substring search.
23. `clear_console`
   - Clears Unity editor console.
24. `run_tests`
   - Starts Unity Test Runner async job (`EditMode` or `PlayMode`) and returns `jobId`.
   - Both test commands return `busy` during compilation or import. If Unity reports a failed script compilation, they return `compilation_failed` before saving scenes, starting a job or replacing previous results. Ordinary Console errors and compiler warnings do not block tests.
   - The deterministic performance suite runs only with `mode=PlayMode` and `includePerformanceTests=true`.
25. `get_test_job`
   - Returns status/progress/failures snapshot for a previously started test job.
26. `run_tests_filtered`
   - Uses the same compilation checks as `run_tests`.
   - Starts filtered async test run (`EditMode` / `PlayMode`) using one or more filters:
   - `testNames`, `groupNames` (regex), `categoryNames`, `assemblyNames`, `testFilter` (alias to regex group filter).
   - Exact deterministic-suite or `Performance` category filters require `includePerformanceTests=true` and `mode=PlayMode`.
27. `build_player`
   - Builds the requested supported target, defaulting to the project's active build target, using enabled build scenes by default.
   - Optional `buildScenes` csv overrides scene list; optional flags `developmentBuild`, `allowDebugging`, `cleanBuild`.
28. `build_status`
   - Returns current build activity flag plus last build summary snapshot.
29. `open_test_results`
   - Opens resolved test results XML file (default auto-discovery) or explicit `outputPath`.
30. `scene_load`
   - Opens a scene by path (`OpenSceneMode.Single`).
31. `open_scene`
   - Alias of `scene_load`.
32. `scene_save`
   - Saves active scene (or to provided `scenePath`).
33. `save_scene`
   - Alias of `scene_save`.
34. `scene_hierarchy`
   - Returns flat hierarchy entries with pagination (`cursor` + `pageSize`).
35. `find_gameobjects`
   - Finds objects by `name`, `tag`, `component`, or `path` with pagination.
36. `list_gameobjects`
   - Lists scene objects in `paths` mode or `detailed` mode with optional `searchTerm` filter and pagination.
37. `get_gameobject`
   - Returns object info by `targetPath`, including transform snapshot and component list.
38. `get_gameobject_full`
   - Returns detailed serialized component snapshots for `targetPath`.
39. `find_asset_references`
   - Returns dependencies/referencers for `assetPath` (`mode=both|dependencies|referencers`, optional recursive traversal).
   - Referencer traversal is intentionally bounded (candidate/time budget) to avoid long main-thread stalls; check `referencersTruncated`.
40. `create_gameobject`
   - Creates a scene object (empty or primitive), optionally parented, with optional transform fields.
41. `create_prefab`
   - Creates/overwrites a prefab asset from scene object `targetPath`, optional `outputPath`.
42. `create_prefab_variant`
   - Creates a prefab variant from existing `prefabPath`, optional `outputPath`.
43. `instantiate_prefab_in_scene`
   - Instantiates prefab asset into active scene, optional parent/transform/name override.
44. `delete_gameobject`
   - Deletes a scene object by `targetPath`.
45. `rename_gameobject`
   - Renames a scene object by `targetPath` + new `name`.
46. `parent_gameobject`
   - Reparents a scene object (`targetPath`) to `parentPath` (empty `parentPath` unparents to scene root).
47. `set_layer`
   - Sets a scene object layer by name or index.
48. `set_tag`
   - Sets a scene object tag (must already exist in Tag Manager).
49. `set_transform`
   - Sets transform fields (position/rotation/scale) by `targetPath`.
50. `manage_component`
   - Supports component `add`, `remove`, `set_property` on target object.
51. `prefab_hierarchy`
   - Returns flat hierarchy entries for a prefab asset (`PrefabUtility.LoadPrefabContents`).
52. `prefab_get_gameobject`
   - Returns prefab object info by `prefabPath` + `targetPath`.
53. `prefab_set_transform`
   - Sets transform fields on a prefab object and saves the prefab asset.
54. `prefab_manage_component`
   - Adds/removes/sets component property on a prefab object and saves the prefab asset.
55. `prefab_create_object`
   - Creates a child object in prefab contents (`Empty` or primitive) and saves the prefab asset.
56. `prefab_delete_object`
   - Deletes a prefab object by `targetPath` and saves the prefab asset (root deletion is blocked).
57. `scene_list_opened`
   - Lists currently opened scenes with active/dirty flags.
58. `scene_set_active`
   - Sets active scene from currently opened scenes (`scenePath` accepts path or name).
59. `scene_unload`
   - Unloads an opened additive scene (`scenePath` accepts path or name; last open scene is protected).
60. `assets_find`
   - Runs `AssetDatabase.FindAssets` query (`searchTerm`) with optional package filtering.
61. `assets_create_folder`
   - Creates a folder under `Assets/` using `parentPath` + `name`.
62. `assets_copy`
   - Copies an asset/folder under `Assets/` from `assetPath` to `outputPath`.
63. `assets_move`
   - Moves/renames an asset/folder under `Assets/` from `assetPath` to `outputPath`.
64. `assets_delete`
   - Deletes an asset/folder under `Assets/` by `assetPath`.
65. `editor_selection_get`
   - Returns Unity editor selection snapshot (count, active object, hierarchy/asset paths).
66. `editor_selection_set`
   - Sets Unity editor selection from `targetPath` and optional `pathsCsv` list.
67. `assets_get_data`
   - Returns asset metadata (`guid`, type, size/date when file-backed) and optional dependency list.
68. `component_get`
   - Returns serialized property snapshot for one component on `targetPath`.
69. `component_list`
   - Lists available Unity component types, optionally filtered by `searchTerm`.
70. `gameobject_duplicate`
   - Duplicates a scene object by `targetPath`, with optional `name`/`parentPath`.
71. `scene_create`
   - Creates a new scene asset at `scenePath` (under `Assets/`).
   - If Unity has an untitled open scene, the server reuses it when empty or auto-saves it to `Assets/__UnityMcpAutoSavedScenes/` before continuing.
72. `scene_get_data`
   - Returns root-object summary for an open scene (`scenePath`) or active scene.
73. `scene_validate`
   - Validates active/open loaded scene and reports missing-script/structure warnings.
74. `assets_create`
   - Creates a text-based asset file under `Assets/` at `assetPath` (optional `content`, `overwrite`).
75. `assets_material_create`
   - Creates a `.mat` material asset under `Assets/` at `outputPath` (optional `shaderName`, `overwrite`).
76. `assets_shader_list_all`
   - Lists available shader names (project shaders + loaded built-ins), optional `searchTerm`.
77. `tags_layers_list`
   - Returns Unity project tags and layers (layer names with resolved indices).

## Error Codes

- `validation_error`
- `unauthorized`
- `not_found`
- `busy`
- `compilation_failed` (HTTP 409 for direct commands). Call `get_console` with `logTypes=error`, fix the script errors, call `refresh` and wait for successful compilation before retrying.
- `conflict`
- `read_only`
- `needs_confirmation`
- `timeout`
- `unknown_command`
- `internal_error`

## Idempotency

- If `idempotencyKey` repeats with the same command within 10 minutes, server returns cached response.
- If `idempotencyKey` repeats with a different command, server returns `conflict`.
- Cache is in-memory, capped to 200 records.

## Mutation Policy

Configured in Unity menu:
- `Tools/Unity MCP/Mutation Policy/Allow All`
- `Tools/Unity MCP/Mutation Policy/Read Only`
- `Tools/Unity MCP/Mutation Policy/Confirm Write`
- `Tools/Unity MCP/Mutation Policy/Status`

Behavior:
- `ReadOnly` blocks mutating commands with `errorCode=read_only`.
- `ConfirmWrite` requires `confirmWrite=true` for mutating commands (`errorCode=needs_confirmation` if omitted).
- `dryRun=true` bypasses mutation-policy blocking and returns a non-mutating preview success payload.

Mutating commands currently include:
- `play_start`, `play_stop`, `play_pause`, `play_step`, `input_sequence_start`, `input_sequence_cancel`, `devtools_toggle_f3`, `devtools_toggle_f4`, `net_start_host`, `net_start_client`, `net_shutdown`, `profiler_capture_start`, `profiler_capture_stop`, `memory_snapshot`, `refresh`, `capture_game_view`, `clear_console`, `run_tests`, `run_tests_filtered`, `build_player`, `scene_load`, `scene_create`, `open_scene`, `scene_save`, `save_scene`, `scene_set_active`, `scene_unload`, `gameobject_duplicate`, `assets_create`, `assets_material_create`, `assets_create_folder`, `assets_copy`, `assets_move`, `assets_delete`, `editor_selection_set`, `create_gameobject`, `create_prefab`, `create_prefab_variant`, `instantiate_prefab_in_scene`, `delete_gameobject`, `rename_gameobject`, `parent_gameobject`, `set_layer`, `set_tag`, `set_transform`, `manage_component`, `prefab_set_transform`, `prefab_manage_component`, `prefab_create_object`, `prefab_delete_object`

## Auth Token Management

Unity menu actions:
- `Tools/Unity MCP/Auth/Set Token From Clipboard`
- `Tools/Unity MCP/Auth/Set Token (Prompt)`
- `Tools/Unity MCP/Auth/Clear Token`
- `Tools/Unity MCP/Auth/Show Status`

Storage:
- `EditorPrefs` key: `UnityMCP.AuthToken`

## Request Journal

- Optional JSON-lines request journal file: `Logs/UnityMcpRequests.log`
- Contains timestamp, command, status code, success/error codes, idempotency replay flag, and duration.

Unity menu actions:
- `Tools/Unity MCP/Journal/Enable`
- `Tools/Unity MCP/Journal/Disable`
- `Tools/Unity MCP/Journal/Status`
- `Tools/Unity MCP/Journal/Rotation/Set 5 MB`
- `Tools/Unity MCP/Journal/Rotation/Set 20 MB`
- `Tools/Unity MCP/Journal/Rotation/Toggle Daily`

Rotation:
- Size-based and optional daily rotation are supported.
- Old rotated archive files are cleaned automatically (retention by age and max archive count).

## Confirm-Write Allowlist

Unity menu actions:
- `Tools/Unity MCP/Mutation Policy/Confirm Write Allowlist/Set From Clipboard`
- `Tools/Unity MCP/Mutation Policy/Confirm Write Allowlist/Set (Prompt)`
- `Tools/Unity MCP/Mutation Policy/Confirm Write Allowlist/Clear`

Behavior:
- When policy is `ConfirmWrite`, commands listed in allowlist bypass `confirmWrite=true` requirement.

## Curl Example

```bash
curl -X POST http://127.0.0.1:8090/ ^
  -H "Content-Type: application/json" ^
  -d "{\"command\":\"get_editor_state\",\"requestId\":\"demo-1\"}"
```

Start tests:

```bash
curl -X POST http://127.0.0.1:8090/ ^
  -H "Content-Type: application/json" ^
  -d "{\"command\":\"run_tests\",\"requestId\":\"tests-1\",\"mode\":\"EditMode\"}"
```

Query test job:

```bash
curl -X POST http://127.0.0.1:8090/ ^
  -H "Content-Type: application/json" ^
  -d "{\"command\":\"get_test_job\",\"requestId\":\"tests-2\",\"jobId\":\"<job-id>\"}"
```

Find by component:

```bash
curl -X POST http://127.0.0.1:8090/ ^
  -H "Content-Type: application/json" ^
  -d "{\"command\":\"find_gameobjects\",\"requestId\":\"scene-1\",\"searchMethod\":\"component\",\"searchTerm\":\"PlayerController\",\"maxCount\":50}"
```

## Development Plan

### Implemented (Phase 10)

- Play/iteration controls:
  - `play_state`, `play_start`, `play_stop`, `play_pause`, `play_step`, `input_sequence_start`, `input_sequence_status`, `input_sequence_cancel`, `devtools_toggle_f3`, `devtools_toggle_f4`
  - `capture_game_view`
- Scene command aliases:
  - `open_scene` (alias of `scene_load`)
  - `save_scene` (alias of `scene_save`)
- Scene object lifecycle:
  - `create_gameobject`, `delete_gameobject`, `rename_gameobject`, `parent_gameobject`
  - `set_layer`, `set_tag`
  - `list_gameobjects`, `get_gameobject_full`
- Scene/prefab authoring:
  - `instantiate_prefab_in_scene`
  - `create_prefab`
  - `create_prefab_variant`
- Asset inspection:
  - `find_asset_references`
- Netcode/coop operations:
  - `net_start_host`, `net_start_client`, `net_shutdown`
  - `net_status`, `net_list_spawned_objects`, `net_metrics_snapshot`
- Test/build automation:
  - `run_tests_filtered`
  - `build_player`, `build_status`
  - `open_test_results`
- Performance diagnostics:
  - `profiler_capture_start`, `profiler_capture_stop`
  - `profiler_worst_cpu_frames`, `profiler_worst_gc_frames`
  - `memory_snapshot`, `memory_diff`

### Implemented (Phase 11)

- MCP schemas include explicit enums/patterns for `mode`, `searchMethod`, `primitiveType`, and vector-string fields (`position`, `rotation`, `scale`).
- `resources/read` includes `unitymcp://journal-tail?lines=80` for bounded request-journal diagnostics.
- Integration coverage includes negative checks for mutation-policy gates (`ReadOnly`, `ConfirmWrite`) and idempotency key conflicts.

### Implemented (Phase 12)

- Scene context commands:
  - `scene_list_opened`, `scene_set_active`, `scene_unload`
- Asset management commands:
  - `assets_find`, `assets_create_folder`, `assets_copy`, `assets_move`, `assets_delete`
- Editor selection bridge:
  - `editor_selection_get`, `editor_selection_set`

### Implemented (Phase 13)

- Component inspection and discovery:
  - `component_get`, `component_list`
- Scene iteration helper:
  - `gameobject_duplicate`
- Asset metadata inspection:
  - `assets_get_data`

### Implemented (Phase 14)

- Scene asset lifecycle and inspection:
  - `scene_create`, `scene_get_data`

### Implemented (Phase 15)

- Asset/polish utilities:
  - `assets_create`
  - `assets_material_create`
  - `assets_shader_list_all`
- Project context helpers:
  - `tags_layers_list`
  - `scene_validate`

### Planned (Next)

- Package-management read operations:
  - `package_list`
  - `package_search`
- Package-management mutations (deferred; add only when needed):
  - `package_add`
  - `package_remove`
