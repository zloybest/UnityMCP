using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.Controls;
using UnityEngine.InputSystem.LowLevel;

public static partial class UnityMCPServer
{
    private static readonly HashSet<Key> SimulatedKeyboardKeys = new();

    private enum InputSequenceStepType
    {
        Press,
        Release,
        MoveDelta,
        ScrollDelta,
        WaitFrames,
        WaitMs
    }

    private sealed class InputSequenceStep
    {
        public InputSequenceStepType type;
        public string controlPath;
        public float scalarValue;
        public Vector2 vectorValue;
        public int intValue;
    }

    private sealed class InputSequenceJobState
    {
        public string sequenceId;
        public string status;
        public string error;
        public string note;
        public int repeatCount;
        public int repeatsCompleted;
        public int totalSteps;
        public int executedSteps;
        public int currentStepIndex;
        public int waitFramesRemaining;
        public double waitUntilEditorTime;
        public List<InputSequenceStep> steps;
    }

    private static readonly Dictionary<string, InputSequenceJobState> InputSequenceJobs = new Dictionary<string, InputSequenceJobState>(StringComparer.Ordinal);
    private static readonly List<string> ActiveInputSequenceOrder = new List<string>();

    private static SimpleUnityMcpResponse HandlePlayPause(SimpleUnityMcpRequest request)
    {
        string mode = string.IsNullOrWhiteSpace(request.mode) ? "toggle" : request.mode.Trim().ToLowerInvariant();
        bool requested = false;
        string action;

        try
        {
            switch (mode)
            {
                case "toggle":
                    EditorApplication.isPaused = !EditorApplication.isPaused;
                    requested = true;
                    action = EditorApplication.isPaused ? "pause" : "resume";
                    break;
                case "pause":
                    if (!EditorApplication.isPaused)
                    {
                        EditorApplication.isPaused = true;
                        requested = true;
                    }

                    action = "pause";
                    break;
                case "resume":
                case "unpause":
                    if (EditorApplication.isPaused)
                    {
                        EditorApplication.isPaused = false;
                        requested = true;
                    }

                    action = "resume";
                    break;
                default:
                    return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", $"Invalid mode '{request.mode}'. Allowed: toggle, pause, resume.");
            }
        }
        catch (Exception ex)
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "internal_error", $"Failed to change pause state: {ex.Message}");
        }

        PlayActionData data = new PlayActionData
        {
            action = action,
            requested = requested,
            isPlaying = EditorApplication.isPlaying,
            isPaused = EditorApplication.isPaused,
            willChangePlaymode = EditorApplication.isPlayingOrWillChangePlaymode
        };

        return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(data));
    }

    private static SimpleUnityMcpResponse HandlePlayStep(SimpleUnityMcpRequest request)
    {
        bool stepped = false;
        try
        {
            if (EditorApplication.isPlaying && EditorApplication.isPaused)
            {
                EditorApplication.Step();
                stepped = true;
            }
        }
        catch (Exception ex)
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "internal_error", $"Failed to step play mode: {ex.Message}");
        }

        PlayStepData data = new PlayStepData
        {
            stepped = stepped,
            isPlaying = EditorApplication.isPlaying,
            isPaused = EditorApplication.isPaused,
            willChangePlaymode = EditorApplication.isPlayingOrWillChangePlaymode
        };

        return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(data));
    }

    private static SimpleUnityMcpResponse HandleInputSequenceStart(SimpleUnityMcpRequest request)
    {
        if (!EditorApplication.isPlaying)
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "busy", "input_sequence_start requires play mode.");
        }

        if (string.IsNullOrWhiteSpace(request.inputSequence))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "inputSequence is required.");
        }

        if (!TryParseInputSequenceScript(request.inputSequence, out List<InputSequenceStep> steps, out string parseError))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", parseError);
        }

        int repeatCount = request.repeatCount <= 0 ? 1 : Mathf.Clamp(request.repeatCount, 1, 1000);
        string sequenceId = Guid.NewGuid().ToString("N");
        InputSequenceJobState job = new InputSequenceJobState
        {
            sequenceId = sequenceId,
            status = "running",
            error = string.Empty,
            note = "Started.",
            repeatCount = repeatCount,
            repeatsCompleted = 0,
            totalSteps = steps.Count,
            executedSteps = 0,
            currentStepIndex = 0,
            waitFramesRemaining = 0,
            waitUntilEditorTime = 0d,
            steps = steps
        };

        InputSequenceJobs[sequenceId] = job;
        ActiveInputSequenceOrder.Add(sequenceId);

        InputSequenceStartData data = new InputSequenceStartData
        {
            sequenceId = sequenceId,
            status = job.status,
            totalSteps = job.totalSteps,
            repeatCount = repeatCount,
            note = $"Input sequence started with {job.totalSteps} step(s)."
        };

        return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(data));
    }

    private static SimpleUnityMcpResponse HandleInputSequenceStatus(SimpleUnityMcpRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.sequenceId))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "sequenceId is required.");
        }

        string sequenceId = request.sequenceId.Trim();
        if (!InputSequenceJobs.TryGetValue(sequenceId, out InputSequenceJobState job))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "not_found", $"Input sequence not found: {sequenceId}");
        }

        InputSequenceStatusData data = BuildInputSequenceStatusData(job);
        return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(data));
    }

    private static SimpleUnityMcpResponse HandleInputSequenceCancel(SimpleUnityMcpRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.sequenceId))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "sequenceId is required.");
        }

        string sequenceId = request.sequenceId.Trim();
        if (!InputSequenceJobs.TryGetValue(sequenceId, out InputSequenceJobState job))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "not_found", $"Input sequence not found: {sequenceId}");
        }

        if (string.Equals(job.status, "running", StringComparison.OrdinalIgnoreCase))
        {
            job.status = "canceled";
            job.note = "Canceled by request.";
            ActiveInputSequenceOrder.Remove(sequenceId);
        }

        InputSequenceStatusData data = BuildInputSequenceStatusData(job);
        return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(data));
    }

    private static InputSequenceStatusData BuildInputSequenceStatusData(InputSequenceJobState job)
    {
        return new InputSequenceStatusData
        {
            sequenceId = job.sequenceId ?? string.Empty,
            status = job.status ?? string.Empty,
            totalSteps = Mathf.Max(0, job.totalSteps),
            executedSteps = Mathf.Max(0, job.executedSteps),
            currentStepIndex = Mathf.Max(0, job.currentStepIndex),
            repeatsCompleted = Mathf.Max(0, job.repeatsCompleted),
            repeatCount = Mathf.Max(1, job.repeatCount),
            error = job.error ?? string.Empty,
            note = job.note ?? string.Empty
        };
    }

    private static bool TryParseInputSequenceScript(string script, out List<InputSequenceStep> steps, out string error)
    {
        steps = new List<InputSequenceStep>();
        error = string.Empty;

        string[] tokens = script.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < tokens.Length; i++)
        {
            string token = tokens[i].Trim();
            if (string.IsNullOrWhiteSpace(token))
            {
                continue;
            }

            string[] parts = token.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0)
            {
                continue;
            }

            string action = parts[0].Trim().ToLowerInvariant();
            switch (action)
            {
                case "tap":
                    if (parts.Length < 2)
                    {
                        error = $"tap requires control path: '{token}'";
                        return false;
                    }

                    if (!TryNormalizeInputControlPath(parts[1], out string tapControlPath, out error))
                    {
                        return false;
                    }

                    steps.Add(new InputSequenceStep { type = InputSequenceStepType.Press, controlPath = tapControlPath, scalarValue = 1f });
                    steps.Add(new InputSequenceStep { type = InputSequenceStepType.WaitFrames, intValue = 1 });
                    steps.Add(new InputSequenceStep { type = InputSequenceStepType.Release, controlPath = tapControlPath, scalarValue = 0f });
                    break;

                case "press":
                case "release":
                    if (parts.Length < 2)
                    {
                        error = $"{action} requires control path: '{token}'";
                        return false;
                    }

                    if (!TryNormalizeInputControlPath(parts[1], out string pressControlPath, out error))
                    {
                        return false;
                    }

                    steps.Add(new InputSequenceStep
                    {
                        type = action == "press" ? InputSequenceStepType.Press : InputSequenceStepType.Release,
                        controlPath = pressControlPath,
                        scalarValue = action == "press" ? 1f : 0f
                    });
                    break;

                case "wait_frames":
                    if (parts.Length < 2 || !int.TryParse(parts[1], out int waitFrames) || waitFrames < 1)
                    {
                        error = $"wait_frames requires positive integer: '{token}'";
                        return false;
                    }

                    steps.Add(new InputSequenceStep { type = InputSequenceStepType.WaitFrames, intValue = waitFrames });
                    break;

                case "wait_ms":
                    if (parts.Length < 2 || !int.TryParse(parts[1], out int waitMs) || waitMs < 1)
                    {
                        error = $"wait_ms requires positive integer: '{token}'";
                        return false;
                    }

                    steps.Add(new InputSequenceStep { type = InputSequenceStepType.WaitMs, intValue = waitMs });
                    break;

                case "move":
                    if (parts.Length < 2 || !TryParseInputSequenceVector2(parts[1], out Vector2 moveVector))
                    {
                        error = $"move requires vector 'x,y': '{token}'";
                        return false;
                    }

                    steps.Add(new InputSequenceStep { type = InputSequenceStepType.MoveDelta, vectorValue = moveVector });
                    break;

                case "scroll":
                    if (parts.Length < 2 || !TryParseInputSequenceVector2(parts[1], out Vector2 scrollVector))
                    {
                        error = $"scroll requires vector 'x,y': '{token}'";
                        return false;
                    }

                    steps.Add(new InputSequenceStep { type = InputSequenceStepType.ScrollDelta, vectorValue = scrollVector });
                    break;

                default:
                    error = $"Unknown input sequence action '{action}' in token '{token}'.";
                    return false;
            }
        }

        if (steps.Count == 0)
        {
            error = "inputSequence contains no executable steps.";
            return false;
        }

        return true;
    }

    private static bool TryParseInputSequenceVector2(string raw, out Vector2 value)
    {
        value = Vector2.zero;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        string[] parts = raw.Split(',');
        if (parts.Length != 2)
        {
            return false;
        }

        if (!float.TryParse(parts[0], out float x) || !float.TryParse(parts[1], out float y))
        {
            return false;
        }

        value = new Vector2(x, y);
        return true;
    }

    private static bool TryNormalizeInputControlPath(string rawControl, out string normalizedPath, out string error)
    {
        normalizedPath = string.Empty;
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(rawControl))
        {
            error = "Control path is empty.";
            return false;
        }

        string token = rawControl.Trim().ToLowerInvariant();
        if (token.StartsWith("<keyboard>/", StringComparison.Ordinal) ||
            token.StartsWith("<mouse>/", StringComparison.Ordinal))
        {
            normalizedPath = rawControl.Trim();
            return true;
        }

        if (token.StartsWith("keyboard/", StringComparison.Ordinal))
        {
            normalizedPath = "<Keyboard>/" + token.Substring("keyboard/".Length);
            return true;
        }

        if (token.StartsWith("mouse/", StringComparison.Ordinal))
        {
            string mouseControl = token.Substring("mouse/".Length);
            switch (mouseControl)
            {
                case "left":
                    mouseControl = "leftButton";
                    break;
                case "right":
                    mouseControl = "rightButton";
                    break;
                case "middle":
                    mouseControl = "middleButton";
                    break;
            }

            normalizedPath = "<Mouse>/" + mouseControl;
            return true;
        }

        error = $"Unsupported control path '{rawControl}'. Use keyboard/<key> or mouse/<control>.";
        return false;
    }

    private static bool ExecuteInputStep(InputSequenceStep step, out string error)
    {
        error = string.Empty;
        if (step == null)
        {
            error = "Input sequence step is null.";
            return false;
        }

        switch (step.type)
        {
            case InputSequenceStepType.Press:
            case InputSequenceStepType.Release:
                if (string.IsNullOrWhiteSpace(step.controlPath))
                {
                    error = "Step control path is empty.";
                    return false;
                }

                InputControl control = InputSystem.FindControl(step.controlPath);
                if (control == null)
                {
                    error = $"Control not found: {step.controlPath}";
                    return false;
                }

                if (control is KeyControl keyControl)
                {
                    if (step.type == InputSequenceStepType.Press)
                    {
                        SimulatedKeyboardKeys.Add(keyControl.keyCode);
                    }
                    else
                    {
                        SimulatedKeyboardKeys.Remove(keyControl.keyCode);
                    }

                    Key[] pressedKeys = new Key[SimulatedKeyboardKeys.Count];
                    SimulatedKeyboardKeys.CopyTo(pressedKeys);
                    InputSystem.QueueStateEvent(keyControl.device, new KeyboardState(pressedKeys));
                    return true;
                }

                if (control is AxisControl axisControl)
                {
                    InputState.Change(axisControl, step.scalarValue);
                    return true;
                }

                error = $"Control '{step.controlPath}' is not a button/axis control.";
                return false;

            case InputSequenceStepType.MoveDelta:
                if (Mouse.current == null || Mouse.current.delta == null)
                {
                    error = "Mouse delta control is not available.";
                    return false;
                }

                InputSystem.QueueDeltaStateEvent(Mouse.current.delta, step.vectorValue);
                return true;

            case InputSequenceStepType.ScrollDelta:
                if (Mouse.current == null || Mouse.current.scroll == null)
                {
                    error = "Mouse scroll control is not available.";
                    return false;
                }

                InputSystem.QueueDeltaStateEvent(Mouse.current.scroll, step.vectorValue);
                return true;

            default:
                error = $"Unsupported executable step type: {step.type}";
                return false;
        }
    }

    private static void ProcessInputSequenceJobs()
    {
        if (ActiveInputSequenceOrder.Count == 0)
        {
            return;
        }

        double now = EditorApplication.timeSinceStartup;
        for (int i = ActiveInputSequenceOrder.Count - 1; i >= 0; i--)
        {
            string sequenceId = ActiveInputSequenceOrder[i];
            if (!InputSequenceJobs.TryGetValue(sequenceId, out InputSequenceJobState job) ||
                !string.Equals(job.status, "running", StringComparison.OrdinalIgnoreCase))
            {
                ActiveInputSequenceOrder.RemoveAt(i);
                continue;
            }

            if (!EditorApplication.isPlaying)
            {
                job.status = "failed";
                job.error = "Input sequence requires play mode.";
                job.note = "Stopped because play mode ended.";
                ActiveInputSequenceOrder.RemoveAt(i);
                continue;
            }

            if (job.waitFramesRemaining > 0)
            {
                job.waitFramesRemaining--;
                continue;
            }

            if (job.waitUntilEditorTime > now)
            {
                continue;
            }

            if (job.currentStepIndex >= job.steps.Count)
            {
                job.repeatsCompleted++;
                if (job.repeatsCompleted >= job.repeatCount)
                {
                    job.status = "succeeded";
                    job.note = "Completed.";
                    ActiveInputSequenceOrder.RemoveAt(i);
                    continue;
                }

                job.currentStepIndex = 0;
                continue;
            }

            InputSequenceStep step = job.steps[job.currentStepIndex];
            job.currentStepIndex++;
            job.executedSteps++;

            if (step.type == InputSequenceStepType.WaitFrames)
            {
                job.waitFramesRemaining = Mathf.Max(0, step.intValue - 1);
                continue;
            }

            if (step.type == InputSequenceStepType.WaitMs)
            {
                job.waitUntilEditorTime = now + Mathf.Max(1, step.intValue) / 1000.0d;
                continue;
            }

            if (!ExecuteInputStep(step, out string error))
            {
                job.status = "failed";
                job.error = error;
                job.note = "Execution failed.";
                ActiveInputSequenceOrder.RemoveAt(i);
                continue;
            }

        }
    }

    private static SimpleUnityMcpResponse HandleDevToolsToggleF3(SimpleUnityMcpRequest request)
    {
        if (!EditorApplication.isPlaying)
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "busy", "devtools_toggle_f3 requires play mode.");
        }

        Type managerType = ResolveOptionalType("DevToolsManager");
        object manager = FindOptionalSceneObject(managerType);
        if (manager == null)
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "not_found", "Optional DevToolsManager integration was not found in the project or active scene.");
        }

        if (!TryInvokeOptionalMethod(manager, "ToggleMouseOverride", Array.Empty<object>(), out _, out Exception toggleError))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "not_found", "Optional DevToolsManager.ToggleMouseOverride method was not found.");
        }

        if (toggleError != null)
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "internal_error", $"Failed to toggle F3 behavior: {toggleError.Message}");
        }

        object panel = FindOptionalSceneObject(ResolveOptionalType("DevToolsBalancePanel"));
        bool panelVisible = TryReadPanelVisibility(panel, out bool panelState) && panelState;

        DevToolsToggleData data = new DevToolsToggleData
        {
            action = "devtools_toggle_f3",
            requested = true,
            success = true,
            isPlaying = EditorApplication.isPlaying,
            mouseOverrideActive = Convert.ToBoolean(GetOptionalStaticMember(managerType, "IsMouseLookBlocked") ?? false),
            panelVisible = panelVisible,
            note = "Toggled DevTools F3 mouse override directly."
        };

        return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(data));
    }

    private static SimpleUnityMcpResponse HandleDevToolsToggleF4(SimpleUnityMcpRequest request)
    {
        if (!EditorApplication.isPlaying)
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "busy", "devtools_toggle_f4 requires play mode.");
        }

        Type panelType = ResolveOptionalType("DevToolsBalancePanel");
        object panel = FindOptionalSceneObject(panelType);
        if (panel == null)
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "not_found", "Optional DevToolsBalancePanel integration was not found in the project or active scene.");
        }

        if (!TryReadPanelVisibility(panel, out bool currentState))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "internal_error", "DevToolsBalancePanel.isPanelVisible field not found.");
        }

        bool nextState = !currentState;
        try
        {
            if (!TrySetOptionalMember(panel, "isPanelVisible", nextState))
            {
                return SimpleUnityMcpResponse.CreateError(request.requestId, "internal_error", "DevToolsBalancePanel.isPanelVisible field could not be written.");
            }
        }
        catch (Exception ex)
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "internal_error", $"Failed to toggle F4 behavior: {ex.Message}");
        }

        DevToolsToggleData data = new DevToolsToggleData
        {
            action = "devtools_toggle_f4",
            requested = true,
            success = true,
            isPlaying = EditorApplication.isPlaying,
            mouseOverrideActive = Convert.ToBoolean(GetOptionalStaticMember(ResolveOptionalType("DevToolsManager"), "IsMouseLookBlocked") ?? false),
            panelVisible = nextState,
            note = "Toggled DevTools F4 balance panel directly."
        };

        return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(data));
    }

    private static bool TryReadPanelVisibility(object panel, out bool value)
    {
        value = false;
        if (panel == null)
        {
            return false;
        }

        try
        {
            object rawValue = GetOptionalMember(panel, "isPanelVisible");
            if (rawValue == null)
            {
                return false;
            }

            value = Convert.ToBoolean(rawValue);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static SimpleUnityMcpResponse HandleCaptureGameView(SimpleUnityMcpRequest request)
    {
        if (!TryResolveCaptureOutputPath(request.outputPath, out string relativePath, out string absolutePath, out string error))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", error);
        }

        int superSize = Mathf.Clamp(request.superSize <= 0 ? 1 : request.superSize, 1, 4);

        try
        {
            Type gameViewType = Type.GetType("UnityEditor.GameView,UnityEditor");
            if (gameViewType != null)
            {
                EditorWindow.FocusWindowIfItsOpen(gameViewType);
            }

            ScreenCapture.CaptureScreenshot(absolutePath, superSize);
        }
        catch (Exception ex)
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "internal_error", $"Failed to capture Game view: {ex.Message}");
        }

        CaptureGameViewData data = new CaptureGameViewData
        {
            captured = true,
            outputPath = relativePath,
            absolutePath = absolutePath,
            superSize = superSize,
            isPlaying = EditorApplication.isPlaying,
            isPaused = EditorApplication.isPaused,
            fileExistsNow = File.Exists(absolutePath)
        };

        return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(data));
    }

    private static SimpleUnityMcpResponse HandleCreatePrefab(SimpleUnityMcpRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.targetPath))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "targetPath is required.");
        }

        GameObject source = ResolveGameObjectByPath(request.targetPath.Trim(), includeInactive: true);
        if (source == null)
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "not_found", $"GameObject not found: {request.targetPath}");
        }

        string fallbackName = string.IsNullOrWhiteSpace(request.name) ? source.name : request.name.Trim();
        if (!TryResolvePrefabOutputPath(request.outputPath, fallbackName, out string prefabPath, out string resolveError))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", resolveError);
        }

        GameObject prefabAsset;
        try
        {
            prefabAsset = PrefabUtility.SaveAsPrefabAsset(source, prefabPath, out bool success);
            if (!success || prefabAsset == null)
            {
                return SimpleUnityMcpResponse.CreateError(request.requestId, "internal_error", $"Unity failed to save prefab asset: {prefabPath}");
            }

            AssetDatabase.SaveAssets();
        }
        catch (Exception ex)
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "internal_error", $"Failed to create prefab: {ex.Message}");
        }

        CreatePrefabData data = new CreatePrefabData
        {
            created = true,
            sourcePath = BuildGameObjectPath(source),
            prefabPath = prefabPath,
            prefabName = prefabAsset.name
        };

        return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(data));
    }

    private static SimpleUnityMcpResponse HandleCreatePrefabVariant(SimpleUnityMcpRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.prefabPath))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "prefabPath is required.");
        }

        string sourcePrefabPath = NormalizeAssetPath(request.prefabPath.Trim());
        GameObject sourcePrefab = AssetDatabase.LoadAssetAtPath<GameObject>(sourcePrefabPath);
        if (sourcePrefab == null)
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "not_found", $"Prefab asset not found: {sourcePrefabPath}");
        }

        string fallbackName = string.IsNullOrWhiteSpace(request.name)
            ? $"{Path.GetFileNameWithoutExtension(sourcePrefabPath)}Variant"
            : request.name.Trim();
        if (!TryResolvePrefabOutputPath(request.outputPath, fallbackName, out string variantPath, out string resolveError))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", resolveError);
        }

        if (string.Equals(sourcePrefabPath, variantPath, StringComparison.OrdinalIgnoreCase))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "variant output path must differ from prefabPath.");
        }

        Scene previewScene = default;
        GameObject instance = null;
        GameObject variantPrefab;
        try
        {
            previewScene = EditorSceneManager.NewPreviewScene();
            instance = PrefabUtility.InstantiatePrefab(sourcePrefab, previewScene) as GameObject;
            if (instance == null)
            {
                return SimpleUnityMcpResponse.CreateError(request.requestId, "internal_error", "Failed to instantiate source prefab for variant creation.");
            }

            variantPrefab = PrefabUtility.SaveAsPrefabAsset(instance, variantPath, out bool success);
            if (!success || variantPrefab == null)
            {
                return SimpleUnityMcpResponse.CreateError(request.requestId, "internal_error", $"Unity failed to create prefab variant: {variantPath}");
            }

            AssetDatabase.SaveAssets();
        }
        catch (Exception ex)
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "internal_error", $"Failed to create prefab variant: {ex.Message}");
        }
        finally
        {
            if (instance != null)
            {
                UnityEngine.Object.DestroyImmediate(instance);
            }

            if (previewScene.IsValid())
            {
                EditorSceneManager.ClosePreviewScene(previewScene);
            }
        }

        CreatePrefabVariantData data = new CreatePrefabVariantData
        {
            created = true,
            sourcePrefabPath = sourcePrefabPath,
            variantPrefabPath = variantPath,
            variantName = variantPrefab.name
        };

        return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(data));
    }

    private static bool TryResolveCaptureOutputPath(string requestedPath, out string relativePath, out string absolutePath, out string error)
    {
        relativePath = string.Empty;
        absolutePath = string.Empty;
        error = string.Empty;

        string projectRoot = Path.GetFullPath(Directory.GetCurrentDirectory());
        string candidate = string.IsNullOrWhiteSpace(requestedPath)
            ? Path.Combine("Logs", "UnityMcpCaptures", BuildTimestampedCaptureFileName())
            : requestedPath.Trim();

        if (candidate.EndsWith("/") || candidate.EndsWith("\\"))
        {
            candidate = Path.Combine(candidate, BuildTimestampedCaptureFileName());
        }

        string fullPath = Path.IsPathRooted(candidate)
            ? Path.GetFullPath(candidate)
            : Path.GetFullPath(Path.Combine(projectRoot, candidate));
        if (!fullPath.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
        {
            fullPath += ".png";
        }

        if (!IsPathInsideProject(projectRoot, fullPath))
        {
            error = "outputPath must resolve inside the project directory.";
            return false;
        }

        string directory = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrWhiteSpace(directory))
        {
            error = "Invalid outputPath.";
            return false;
        }

        Directory.CreateDirectory(directory);

        absolutePath = fullPath;
        relativePath = MakeProjectRelativePath(projectRoot, fullPath);
        return true;
    }

    private static bool TryResolvePrefabOutputPath(string requestedPath, string fallbackName, out string prefabPath, out string error)
    {
        prefabPath = string.Empty;
        error = string.Empty;

        string projectRoot = Path.GetFullPath(Directory.GetCurrentDirectory());
        string safeName = SanitizeFileName(string.IsNullOrWhiteSpace(fallbackName) ? "NewPrefab" : fallbackName.Trim());
        string candidate = string.IsNullOrWhiteSpace(requestedPath)
            ? $"Assets/Prefabs/{safeName}.prefab"
            : NormalizeAssetPath(requestedPath.Trim());
        if (candidate.EndsWith("/", StringComparison.Ordinal) || candidate.EndsWith("\\", StringComparison.Ordinal))
        {
            candidate = NormalizeAssetPath($"{candidate}/{safeName}.prefab");
        }

        string extension = Path.GetExtension(candidate);
        if (!string.IsNullOrWhiteSpace(extension) && !string.Equals(extension, ".prefab", StringComparison.OrdinalIgnoreCase))
        {
            error = "outputPath must use .prefab extension.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(extension))
        {
            string fullCandidatePath = Path.GetFullPath(Path.Combine(projectRoot, candidate));
            if (Directory.Exists(fullCandidatePath))
            {
                candidate = NormalizeAssetPath($"{candidate}/{safeName}.prefab");
            }
            else
            {
                candidate = NormalizeAssetPath($"{candidate}.prefab");
            }
        }

        if (!candidate.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase))
        {
            error = "outputPath must be under Assets/ for prefab asset creation.";
            return false;
        }

        string fullPath = Path.GetFullPath(Path.Combine(projectRoot, candidate));
        string directory = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrWhiteSpace(directory))
        {
            error = "Invalid outputPath.";
            return false;
        }

        Directory.CreateDirectory(directory);
        prefabPath = NormalizeAssetPath(candidate);
        return true;
    }

    private static string NormalizeAssetPath(string path)
    {
        return (path ?? string.Empty).Replace('\\', '/');
    }

    private static string BuildTimestampedCaptureFileName()
    {
        return $"gameview_{DateTime.UtcNow:yyyyMMdd_HHmmssfff}.png";
    }

    private static bool IsPathInsideProject(string projectRoot, string candidatePath)
    {
        string normalizedRoot = EnsureTrailingSeparator(Path.GetFullPath(projectRoot));
        string normalizedCandidate = Path.GetFullPath(candidatePath);
        return normalizedCandidate.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase);
    }

    private static string MakeProjectRelativePath(string projectRoot, string fullPath)
    {
        string normalizedRoot = EnsureTrailingSeparator(Path.GetFullPath(projectRoot));
        string normalizedFull = Path.GetFullPath(fullPath);
        if (!normalizedFull.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase))
        {
            return normalizedFull.Replace('\\', '/');
        }

        return normalizedFull.Substring(normalizedRoot.Length).Replace('\\', '/');
    }

    private static string EnsureTrailingSeparator(string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return string.Empty;
        }

        char last = path[path.Length - 1];
        if (last == Path.DirectorySeparatorChar || last == Path.AltDirectorySeparatorChar)
        {
            return path;
        }

        return path + Path.DirectorySeparatorChar;
    }

    private static string SanitizeFileName(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "NewPrefab";
        }

        string result = value.Trim();
        char[] invalid = Path.GetInvalidFileNameChars();
        for (int i = 0; i < invalid.Length; i++)
        {
            result = result.Replace(invalid[i], '_');
        }

        return string.IsNullOrWhiteSpace(result) ? "NewPrefab" : result;
    }
}
