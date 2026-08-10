using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEditor.SceneManagement;
using UnityEditor.TestTools.TestRunner.Api;
using UnityEngine;
using UnityEngine.SceneManagement;

[InitializeOnLoad]
public static partial class UnityMCPServer
{
    private const string ServerVersion = "0.22.2";
    private const string DefaultHost = "127.0.0.1";
    private const string VirtualProjectCloneArgument = "--virtual-project-clone";
    private const string CurrentPlayerTypeName = "Unity.Multiplayer.Playmode.CurrentPlayer";
    private const string AuthTokenEditorPrefsKey = "UnityMCP.AuthToken";
    private const string JournalEnabledEditorPrefsKey = "UnityMCP.JournalEnabled";
    private const string MutationPolicyEditorPrefsKey = "UnityMCP.MutationPolicy";
    private const string ConfirmWriteAllowlistEditorPrefsKey = "UnityMCP.ConfirmWriteAllowlist";
    private const string JournalMaxBytesEditorPrefsKey = "UnityMCP.JournalMaxBytes";
    private const string JournalRotateDailyEditorPrefsKey = "UnityMCP.JournalRotateDaily";
    private const double AutoStartRetrySeconds = 2.0d;
    private const double PortInUseRetrySeconds = 30.0d;

    private static readonly ConcurrentQueue<MainThreadJob> MainThreadJobs = new ConcurrentQueue<MainThreadJob>();
    private static readonly object SyncRoot = new object();
    private static readonly bool ServerAllowedInCurrentEditor = DetectShouldRunServerInCurrentEditor();

    private static TcpListener listener;
    private static TcpClient activeClient;
    private static Thread listenerThread;
    private static volatile bool isRunning;
    private static string currentPrefix;
    private static string cachedAuthToken = string.Empty;
    private static TestRunnerApi testRunnerApi;
    private static UnityMcpTestCallbacks testCallbacks;
    private static readonly object TestSyncRoot = new object();
    private static readonly object BuildSyncRoot = new object();
    private static readonly object IdempotencySyncRoot = new object();
    private static readonly Dictionary<string, TestJobState> TestJobs = new Dictionary<string, TestJobState>();
    private static readonly Dictionary<string, IdempotencyRecord> IdempotencyRecords = new Dictionary<string, IdempotencyRecord>();
    private static readonly object JournalSyncRoot = new object();
    private static string activeTestJobId;
    private static string activeBuildJobId;
    private static BuildJobState lastBuildJob;
    private static MethodInfo logStartGettingEntriesMethod;
    private static MethodInfo logEndGettingEntriesMethod;
    private static MethodInfo logGetCountMethod;
    private static MethodInfo logGetEntryMethod;
    private static MethodInfo logClearMethod;
    private static Type logEntryType;
    private static FieldInfo logModeField;
    private static FieldInfo logMessageField;
    private static FieldInfo logConditionField;
    private static FieldInfo logStackTraceField;
    private static FieldInfo logCallstackField;
    private static FieldInfo logFileField;
    private static FieldInfo logLineField;
    private static bool logReflectionInitialized;
    private const int MaxStoredTestJobs = 10;
    private const int MaxStoredIdempotencyRecords = 200;
    private const long IdempotencyTtlMs = 10 * 60 * 1000;
    private static bool journalEnabled = true;
    private static MutationPolicy mutationPolicy = MutationPolicy.AllowAll;
    private static int journalMaxBytes = 5 * 1024 * 1024;
    private static bool journalRotateDaily = true;
    private const int JournalArchiveRetentionDays = 14;
    private const int JournalArchiveMaxFiles = 60;
    private static HashSet<string> confirmWriteAllowlist = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    private static int unityMainThreadId;
    private static double nextAutoStartAttemptTime;
    private static bool isEditorShuttingDown;
    private static bool portInUseWarningLogged;
    private static bool additionalEditorSuppressionLogged;

    static UnityMCPServer()
    {
        unityMainThreadId = Thread.CurrentThread.ManagedThreadId;
        EditorApplication.update += ProcessMainThreadJobs;
        EditorApplication.update += AutoStartHeartbeat;
        EditorApplication.delayCall += EnsureStarted;
        EditorApplication.delayCall += RefreshAuthTokenCache;
        EditorApplication.delayCall += RefreshPolicyAndJournalCache;
        AssemblyReloadEvents.beforeAssemblyReload += HandleBeforeAssemblyReload;
        AssemblyReloadEvents.afterAssemblyReload += HandleAfterAssemblyReload;
        EditorApplication.quitting += HandleEditorQuitting;
        nextAutoStartAttemptTime = 0d;
        isEditorShuttingDown = false;
        portInUseWarningLogged = false;
        additionalEditorSuppressionLogged = false;
        RestoreTestJobsFromSessionState();
    }

    [MenuItem("Tools/Unity MCP/Start")]
    public static void Start()
    {
        if (!ShouldRunServerInCurrentEditor())
        {
            LogAdditionalEditorSuppressionOnce();
            return;
        }

        lock (SyncRoot)
        {
            if (isRunning)
            {
                return;
            }

            int configuredPort = UnityMCPProjectSettings.instance.Port;
            bool useBroker = ShouldUseReloadSafeBroker();
            int listenerPort = useBroker ? 0 : configuredPort;
            TcpListener newListener = new TcpListener(IPAddress.Loopback, listenerPort);
            newListener.ExclusiveAddressUse = true;

            try
            {
                newListener.Start();
            }
            catch (Exception ex)
            {
                CloseFailedListener(newListener);
                double now = EditorApplication.timeSinceStartup;
                if (IsAddressInUseException(ex))
                {
                    nextAutoStartAttemptTime = now + PortInUseRetrySeconds;
                    if (!portInUseWarningLogged)
                    {
                        Debug.LogWarning(
                            $"[UnityMCP] Listener port {configuredPort} is already in use. " +
                            $"This is expected when another editor instance owns UnityMCP (e.g., Multiplayer Play Mode clone). " +
                            $"Auto-retry every {PortInUseRetrySeconds:0}s.");
                        portInUseWarningLogged = true;
                    }

                    return;
                }

                nextAutoStartAttemptTime = now + AutoStartRetrySeconds;
                Debug.LogWarning($"[UnityMCP] Failed to start listener at {BuildPrefix(DefaultHost, configuredPort)}: {ex.Message}. Auto-retry in {AutoStartRetrySeconds:0.0}s.");
                return;
            }

            listener = newListener;
            currentPrefix = BuildPrefix(DefaultHost, configuredPort);
            int boundPort = ((IPEndPoint)newListener.LocalEndpoint).Port;
            if (useBroker)
            {
                PublishBrokerBackendPort(boundPort);
                EnsureBrokerRunning(configuredPort, force: true);
            }

            isRunning = true;

            listenerThread = new Thread(ListenLoop)
            {
                IsBackground = true,
                Name = "UnityMcpListener"
            };
            listenerThread.Start();
            nextAutoStartAttemptTime = 0d;
            portInUseWarningLogged = false;

            string transport = useBroker ? $"reload-safe broker, backend 127.0.0.1:{boundPort}" : "direct";
            Debug.Log($"[UnityMCP] Started at {currentPrefix} (loopback-only; {transport}).");
        }
    }

    private static void CloseFailedListener(TcpListener failedListener)
    {
        if (failedListener == null)
        {
            return;
        }

        try
        {
            failedListener.Stop();
        }
        catch
        {
            // Preserve the original listener-start exception and retry path.
        }
    }

    [MenuItem("Tools/Unity MCP/Stop")]
    public static void Stop()
    {
        lock (SyncRoot)
        {
            if (!isRunning)
            {
                return;
            }

            isRunning = false;
            ClearBrokerBackendPort();

            try
            {
                activeClient?.Close();
                activeClient = null;
                listener?.Stop();
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[UnityMCP] Stop listener warning: {ex.Message}");
            }
            finally
            {
                listener = null;
            }

            if (listenerThread != null && listenerThread.IsAlive)
            {
                if (!listenerThread.Join(500))
                {
                    Debug.LogWarning("[UnityMCP] Listener thread did not stop within timeout.");
                }
            }

            listenerThread = null;
            Debug.Log("[UnityMCP] Stopped.");
        }
    }

    [MenuItem("Tools/Unity MCP/Status")]
    public static void LogStatus()
    {
        string status = isRunning ? $"running at {currentPrefix}" : "stopped";
        Debug.Log($"[UnityMCP] Status: {status}");
    }

    [MenuItem("Tools/Unity MCP/Auth/Show Status")]
    public static void LogAuthStatus()
    {
        RefreshAuthTokenCache();
        string token = cachedAuthToken;
        bool configured = !string.IsNullOrWhiteSpace(token);
        Debug.Log($"[UnityMCP] Auth token configured: {configured}");
    }

    [MenuItem("Tools/Unity MCP/Auth/Set Token From Clipboard")]
    public static void SetAuthTokenFromClipboard()
    {
        string clipboard = EditorGUIUtility.systemCopyBuffer ?? string.Empty;
        string token = clipboard.Trim();
        if (string.IsNullOrEmpty(token))
        {
            Debug.LogWarning("[UnityMCP] Clipboard is empty. Auth token was not changed.");
            return;
        }

        EditorPrefs.SetString(AuthTokenEditorPrefsKey, token);
        RefreshAuthTokenCache();
        Debug.Log("[UnityMCP] Auth token was set from clipboard.");
    }

    [MenuItem("Tools/Unity MCP/Auth/Set Token (Prompt)")]
    public static void SetAuthTokenFromPrompt()
    {
        UnityMCPTokenPromptWindow.Open(AuthTokenEditorPrefsKey, "Set Unity MCP Auth Token");
    }

    [MenuItem("Tools/Unity MCP/Auth/Clear Token")]
    public static void ClearAuthToken()
    {
        EditorPrefs.DeleteKey(AuthTokenEditorPrefsKey);
        RefreshAuthTokenCache();
        Debug.Log("[UnityMCP] Auth token was cleared.");
    }

    [MenuItem("Tools/Unity MCP/Journal/Enable")]
    public static void EnableJournal()
    {
        EditorPrefs.SetBool(JournalEnabledEditorPrefsKey, true);
        RefreshPolicyAndJournalCache();
        Debug.Log($"[UnityMCP] Journal enabled. File: {GetJournalFilePath()}");
    }

    [MenuItem("Tools/Unity MCP/Journal/Disable")]
    public static void DisableJournal()
    {
        EditorPrefs.SetBool(JournalEnabledEditorPrefsKey, false);
        RefreshPolicyAndJournalCache();
        Debug.Log("[UnityMCP] Journal disabled.");
    }

    [MenuItem("Tools/Unity MCP/Journal/Status")]
    public static void LogJournalStatus()
    {
        RefreshPolicyAndJournalCache();
        Debug.Log($"[UnityMCP] Journal enabled: {journalEnabled}. File: {GetJournalFilePath()}. MaxBytes={journalMaxBytes}. RotateDaily={journalRotateDaily}");
    }

    [MenuItem("Tools/Unity MCP/Journal/Rotation/Set 5 MB")]
    public static void SetJournalRotation5Mb()
    {
        EditorPrefs.SetInt(JournalMaxBytesEditorPrefsKey, 5 * 1024 * 1024);
        RefreshPolicyAndJournalCache();
        Debug.Log("[UnityMCP] Journal rotation size set to 5 MB.");
    }

    [MenuItem("Tools/Unity MCP/Journal/Rotation/Set 20 MB")]
    public static void SetJournalRotation20Mb()
    {
        EditorPrefs.SetInt(JournalMaxBytesEditorPrefsKey, 20 * 1024 * 1024);
        RefreshPolicyAndJournalCache();
        Debug.Log("[UnityMCP] Journal rotation size set to 20 MB.");
    }

    [MenuItem("Tools/Unity MCP/Journal/Rotation/Toggle Daily")]
    public static void ToggleJournalDailyRotation()
    {
        bool current = EditorPrefs.GetBool(JournalRotateDailyEditorPrefsKey, true);
        EditorPrefs.SetBool(JournalRotateDailyEditorPrefsKey, !current);
        RefreshPolicyAndJournalCache();
        Debug.Log($"[UnityMCP] Journal daily rotation: {!current}");
    }

    [MenuItem("Tools/Unity MCP/Mutation Policy/Allow All")]
    public static void SetMutationPolicyAllowAll()
    {
        EditorPrefs.SetString(MutationPolicyEditorPrefsKey, MutationPolicy.AllowAll.ToString());
        RefreshPolicyAndJournalCache();
        Debug.Log("[UnityMCP] Mutation policy set to AllowAll.");
    }

    [MenuItem("Tools/Unity MCP/Mutation Policy/Read Only")]
    public static void SetMutationPolicyReadOnly()
    {
        EditorPrefs.SetString(MutationPolicyEditorPrefsKey, MutationPolicy.ReadOnly.ToString());
        RefreshPolicyAndJournalCache();
        Debug.Log("[UnityMCP] Mutation policy set to ReadOnly.");
    }

    [MenuItem("Tools/Unity MCP/Mutation Policy/Confirm Write")]
    public static void SetMutationPolicyConfirmWrite()
    {
        EditorPrefs.SetString(MutationPolicyEditorPrefsKey, MutationPolicy.ConfirmWrite.ToString());
        RefreshPolicyAndJournalCache();
        Debug.Log("[UnityMCP] Mutation policy set to ConfirmWrite.");
    }

    [MenuItem("Tools/Unity MCP/Mutation Policy/Status")]
    public static void LogMutationPolicyStatus()
    {
        RefreshPolicyAndJournalCache();
        Debug.Log($"[UnityMCP] Mutation policy: {mutationPolicy}. Confirm-write allowlist: {string.Join(", ", confirmWriteAllowlist)}");
    }

    [MenuItem("Tools/Unity MCP/Mutation Policy/Confirm Write Allowlist/Set From Clipboard")]
    public static void SetConfirmWriteAllowlistFromClipboard()
    {
        string clipboard = EditorGUIUtility.systemCopyBuffer ?? string.Empty;
        EditorPrefs.SetString(ConfirmWriteAllowlistEditorPrefsKey, clipboard.Trim());
        RefreshPolicyAndJournalCache();
        Debug.Log($"[UnityMCP] Confirm-write allowlist set: {string.Join(", ", confirmWriteAllowlist)}");
    }

    [MenuItem("Tools/Unity MCP/Mutation Policy/Confirm Write Allowlist/Set (Prompt)")]
    public static void SetConfirmWriteAllowlistFromPrompt()
    {
        UnityMCPTextPromptWindow.Open(
            ConfirmWriteAllowlistEditorPrefsKey,
            "Set Confirm-Write Allowlist",
            "Enter comma-separated command names (e.g. run_tests,refresh).");
    }

    [MenuItem("Tools/Unity MCP/Mutation Policy/Confirm Write Allowlist/Clear")]
    public static void ClearConfirmWriteAllowlist()
    {
        EditorPrefs.DeleteKey(ConfirmWriteAllowlistEditorPrefsKey);
        RefreshPolicyAndJournalCache();
        Debug.Log("[UnityMCP] Confirm-write allowlist cleared.");
    }

    public static UnityMcpStatusSnapshot GetStatusSnapshot()
    {
        if (IsMainUnityThread())
        {
            RefreshAuthTokenCache();
            RefreshPolicyAndJournalCache();
        }

        string[] allowlist;
        lock (SyncRoot)
        {
            allowlist = new string[confirmWriteAllowlist.Count];
            confirmWriteAllowlist.CopyTo(allowlist);
        }

        Array.Sort(allowlist, StringComparer.OrdinalIgnoreCase);

        UnityMcpStatusSnapshot snapshot = new UnityMcpStatusSnapshot
        {
            isRunning = isRunning,
            endpoint = currentPrefix ?? string.Empty,
            configuredPort = UnityMCPProjectSettings.instance.Port,
            autoStart = UnityMCPProjectSettings.instance.AutoStart,
            isMainEditorInstance = ShouldRunServerInCurrentEditor(),
            authTokenConfigured = !string.IsNullOrWhiteSpace(cachedAuthToken),
            journalEnabled = journalEnabled,
            journalFilePath = GetJournalFilePath(),
            journalMaxBytes = journalMaxBytes,
            journalRotateDaily = journalRotateDaily,
            mutationPolicy = mutationPolicy.ToString(),
            confirmWriteAllowlist = allowlist,
            activeTestJobId = activeTestJobId ?? string.Empty
        };

        if (File.Exists(snapshot.journalFilePath))
        {
            try
            {
                snapshot.journalFileSizeBytes = new FileInfo(snapshot.journalFilePath).Length;
            }
            catch
            {
                snapshot.journalFileSizeBytes = -1;
            }
        }
        else
        {
            snapshot.journalFileSizeBytes = 0;
        }

        return snapshot;
    }

    private static void EnsureStarted()
    {
        RefreshAuthTokenCache();
        RefreshPolicyAndJournalCache();
        TryStartIfNeeded(force: true);
    }

    private static void AutoStartHeartbeat()
    {
        if (isRunning)
        {
            EnsureBrokerRunning(UnityMCPProjectSettings.instance.Port, force: false);
            return;
        }

        TryStartIfNeeded(force: false);
    }

    private static void TryStartIfNeeded(bool force)
    {
        if (isEditorShuttingDown || isRunning)
        {
            return;
        }

        if (!ShouldRunServerInCurrentEditor())
        {
            LogAdditionalEditorSuppressionOnce();
            return;
        }

        if (!UnityMCPProjectSettings.instance.AutoStart)
        {
            return;
        }

        if (EditorApplication.isCompiling || EditorApplication.isUpdating)
        {
            nextAutoStartAttemptTime = EditorApplication.timeSinceStartup + AutoStartRetrySeconds;
            return;
        }

        double now = EditorApplication.timeSinceStartup;
        if (!force && now < nextAutoStartAttemptTime)
        {
            return;
        }

        Start();
        if (!isRunning)
        {
            nextAutoStartAttemptTime = now + AutoStartRetrySeconds;
        }
    }

    private static bool ShouldRunServerInCurrentEditor()
    {
        return ServerAllowedInCurrentEditor;
    }

    private static bool DetectShouldRunServerInCurrentEditor()
    {
        bool? isMainEditorFromApi = TryReadCurrentPlayerIsMainEditor(out bool isMainEditor)
            ? isMainEditor
            : (bool?)null;

        return ShouldRunServerForEditorInstance(Environment.GetCommandLineArgs(), isMainEditorFromApi);
    }

    private static bool ShouldRunServerForEditorInstance(string[] commandLineArgs, bool? isMainEditorFromApi)
    {
        if (commandLineArgs != null)
        {
            for (int i = 0; i < commandLineArgs.Length; i++)
            {
                if (string.Equals(commandLineArgs[i], VirtualProjectCloneArgument, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }
        }

        return isMainEditorFromApi != false;
    }

    private static bool TryReadCurrentPlayerIsMainEditor(out bool isMainEditor)
    {
        isMainEditor = true;

        try
        {
            Type currentPlayerType = null;
            System.Reflection.Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
            for (int i = 0; i < assemblies.Length && currentPlayerType == null; i++)
            {
                currentPlayerType = assemblies[i].GetType(CurrentPlayerTypeName, throwOnError: false);
            }

            PropertyInfo property = currentPlayerType?.GetProperty(
                "IsMainEditor",
                BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            if (property?.PropertyType != typeof(bool))
            {
                return false;
            }

            isMainEditor = (bool)property.GetValue(null);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void LogAdditionalEditorSuppressionOnce()
    {
        if (additionalEditorSuppressionLogged)
        {
            return;
        }

        additionalEditorSuppressionLogged = true;
        Debug.Log(
            "[UnityMCP] Server startup is disabled in this Multiplayer Play Mode additional Editor. " +
            "The main Editor exclusively owns the configured MCP endpoint.");
    }

    private static string BuildPrefix(string host, int port)
    {
        return $"http://{host}:{port}/";
    }

    private static bool IsMainUnityThread()
    {
        return Thread.CurrentThread.ManagedThreadId == unityMainThreadId;
    }

    private static bool IsLoopbackRequest(UnityMcpHttpRequest request)
    {
        IPAddress address = request?.RemoteEndPoint?.Address;
        return address != null && IPAddress.IsLoopback(address);
    }

    private static bool IsAddressInUseException(Exception exception)
    {
        if (exception == null)
        {
            return false;
        }

        if (exception is SocketException socketException)
        {
            int errorCode = socketException.ErrorCode;
            if (errorCode == 183 || errorCode == 10048)
            {
                return true;
            }
        }

        string message = exception.Message ?? string.Empty;
        if (message.IndexOf("Address already in use", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            return true;
        }

        if (message.IndexOf("Only one usage of each socket address", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            return true;
        }

        return false;
    }

    private static void HandleBeforeAssemblyReload()
    {
        nextAutoStartAttemptTime = EditorApplication.timeSinceStartup + AutoStartRetrySeconds;
        Stop();
    }

    private static void HandleAfterAssemblyReload()
    {
        isEditorShuttingDown = false;
        nextAutoStartAttemptTime = 0d;
        EditorApplication.delayCall += EnsureStarted;
    }

    private static void HandleEditorQuitting()
    {
        isEditorShuttingDown = true;
        Stop();
    }

    private static void ListenLoop()
    {
        while (isRunning)
        {
            UnityMcpHttpContext context = null;
            try
            {
                TcpClient client = listener?.AcceptTcpClient();
                if (client != null)
                {
                    activeClient = client;
                    context = UnityMcpHttpContext.Read(client);
                }
            }
            catch (SocketException)
            {
                if (!isRunning)
                {
                    break;
                }
            }
            catch (ObjectDisposedException)
            {
                if (!isRunning)
                {
                    break;
                }
            }
            catch (ThreadAbortException)
            {
                break;
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[UnityMCP] Listener loop warning: {ex.Message}");
            }

            if (context == null)
            {
                activeClient?.Close();
                activeClient = null;
                continue;
            }

            try
            {
                HandleContext(context);
            }
            finally
            {
                context.Dispose();
                activeClient = null;
            }
        }
    }

    private static void HandleContext(UnityMcpHttpContext context)
    {
        long startedUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        if (!IsLoopbackRequest(context?.Request))
        {
            SimpleUnityMcpResponse forbiddenResponse = SimpleUnityMcpResponse.CreateError(null, "unauthorized", "Only loopback clients are allowed.");
            WriteResponse(context, forbiddenResponse, 403);
            WriteJournalEntry(null, forbiddenResponse, 403, startedUnixMs, idempotentReplay: false);
            return;
        }

        if (context.Request.HttpMethod != "POST")
        {
            SimpleUnityMcpResponse response = SimpleUnityMcpResponse.CreateError(null, "validation_error", "Only POST is supported.");
            WriteResponse(context, response, 405);
            WriteJournalEntry(null, response, 405, startedUnixMs, idempotentReplay: false);
            return;
        }

        string body;
        try
        {
            using (StreamReader reader = new StreamReader(context.Request.InputStream, context.Request.ContentEncoding))
            {
                body = reader.ReadToEnd();
            }
        }
        catch (Exception ex)
        {
            SimpleUnityMcpResponse response = SimpleUnityMcpResponse.CreateError(null, "validation_error", $"Invalid request JSON: {ex.Message}");
            WriteResponse(context, response, 400);
            WriteJournalEntry(null, response, 400, startedUnixMs, idempotentReplay: false);
            return;
        }

        if (TryHandleMcpJsonRpc(context, body, startedUnixMs))
        {
            return;
        }

        SimpleUnityMcpRequest request;
        try
        {
            request = JsonUtility.FromJson<SimpleUnityMcpRequest>(body);
        }
        catch (Exception ex)
        {
            SimpleUnityMcpResponse response = SimpleUnityMcpResponse.CreateError(null, "validation_error", $"Invalid request JSON: {ex.Message}");
            WriteResponse(context, response, 400);
            WriteJournalEntry(null, response, 400, startedUnixMs, idempotentReplay: false);
            return;
        }

        if (request == null || string.IsNullOrWhiteSpace(request.command))
        {
            SimpleUnityMcpResponse response = SimpleUnityMcpResponse.CreateError(request?.requestId, "validation_error", "Missing command.");
            WriteResponse(context, response, 400);
            WriteJournalEntry(request, response, 400, startedUnixMs, idempotentReplay: false);
            return;
        }

        SimpleUnityMcpResponse finalResponse = ExecuteSimpleRequest(request, out int statusCode, out bool idempotentReplay);
        WriteResponse(context, finalResponse, statusCode);
        WriteJournalEntry(request, finalResponse, statusCode, startedUnixMs, idempotentReplay);
    }

    private static SimpleUnityMcpResponse ExecuteSimpleRequest(SimpleUnityMcpRequest request, out int statusCode, out bool idempotentReplay)
    {
        idempotentReplay = false;

        if (!ValidateAuth(request, out string authError))
        {
            statusCode = 401;
            return SimpleUnityMcpResponse.CreateError(request.requestId, "unauthorized", authError);
        }

        if (request != null && request.dryRun && IsMutationCommand(request.command))
        {
            statusCode = 200;
            DryRunData data = BuildDryRunData(request);
            return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(data));
        }

        if (!ValidateMutationPolicy(request, out string mutationErrorCode, out string mutationError))
        {
            SimpleUnityMcpResponse mutationResponse = SimpleUnityMcpResponse.CreateError(request.requestId, mutationErrorCode, mutationError);
            statusCode = GetHttpStatusCode(mutationResponse);
            return mutationResponse;
        }

        if (TryGetIdempotentResponse(request, out SimpleUnityMcpResponse cachedResponse))
        {
            idempotentReplay = true;
            statusCode = GetHttpStatusCode(cachedResponse);
            return cachedResponse;
        }

        int timeoutMs = Mathf.Clamp(request.timeoutMs <= 0 ? 15000 : request.timeoutMs, 1000, 180000);
        if (!TryDispatchToMainThread(request, timeoutMs, out SimpleUnityMcpResponse response))
        {
            statusCode = 504;
            return SimpleUnityMcpResponse.CreateError(request.requestId, "timeout", $"Request timed out after {timeoutMs}ms.");
        }

        StoreIdempotentResponse(request, response);
        statusCode = GetHttpStatusCode(response);
        return response;
    }

    private static bool TryDispatchToMainThread(SimpleUnityMcpRequest request, int timeoutMs, out SimpleUnityMcpResponse response)
    {
        MainThreadJob job = new MainThreadJob(request);
        MainThreadJobs.Enqueue(job);

        if (!job.completed.Wait(timeoutMs))
        {
            response = null;
            return false;
        }

        response = job.response ?? SimpleUnityMcpResponse.CreateError(request.requestId, "internal_error", "Internal error: no response.");
        return true;
    }

    private static void ProcessMainThreadJobs()
    {
        unityMainThreadId = Thread.CurrentThread.ManagedThreadId;
        RefreshAuthTokenCache();
        RefreshPolicyAndJournalCache();
        while (MainThreadJobs.TryDequeue(out MainThreadJob job))
        {
            try
            {
                job.response = HandleCommand(job.request);
            }
            catch (Exception ex)
            {
                job.response = SimpleUnityMcpResponse.CreateError(job.request?.requestId, "internal_error", ex.Message);
            }
            finally
            {
                job.completed.Set();
            }
        }

        ProcessInputSequenceJobs();
    }

    private static SimpleUnityMcpResponse HandleCommand(SimpleUnityMcpRequest request)
    {
        string command = request.command.Trim().ToLowerInvariant();
        switch (command)
        {
            case "ping":
                return HandlePing(request);
            case "get_editor_state":
                return HandleGetEditorState(request);
            case "play_state":
                return HandlePlayState(request);
            case "play_start":
                return HandlePlayStart(request);
            case "play_stop":
                return HandlePlayStop(request);
            case "play_pause":
                return HandlePlayPause(request);
            case "play_step":
                return HandlePlayStep(request);
            case "input_sequence_start":
                return HandleInputSequenceStart(request);
            case "input_sequence_status":
                return HandleInputSequenceStatus(request);
            case "input_sequence_cancel":
                return HandleInputSequenceCancel(request);
            case "devtools_toggle_f3":
                return HandleDevToolsToggleF3(request);
            case "devtools_toggle_f4":
                return HandleDevToolsToggleF4(request);
            case "net_start_host":
                return HandleNetStartHost(request);
            case "net_start_client":
                return HandleNetStartClient(request);
            case "net_shutdown":
                return HandleNetShutdown(request);
            case "net_status":
                return HandleNetStatus(request);
            case "net_list_spawned_objects":
                return HandleNetListSpawnedObjects(request);
            case "net_metrics_snapshot":
                return HandleNetMetricsSnapshot(request);
            case "profiler_capture_start":
                return HandleProfilerCaptureStart(request);
            case "profiler_capture_stop":
                return HandleProfilerCaptureStop(request);
            case "profiler_frame_details":
                return HandleProfilerFrameDetails(request);
            case "profiler_worst_cpu_frames":
                return HandleProfilerWorstCpuFrames(request);
            case "profiler_worst_gc_frames":
                return HandleProfilerWorstGcFrames(request);
            case "memory_snapshot":
                return HandleMemorySnapshot(request);
            case "memory_diff":
                return HandleMemoryDiff(request);
            case "refresh":
                return HandleRefresh(request);
            case "capture_game_view":
                return HandleCaptureGameView(request);
            case "get_console":
                return HandleGetConsole(request);
            case "clear_console":
                return HandleClearConsole(request);
            case "run_tests":
                return HandleRunTests(request);
            case "run_tests_filtered":
                return HandleRunTestsFiltered(request);
            case "get_test_job":
                return HandleGetTestJob(request);
            case "build_player":
                return HandleBuildPlayer(request);
            case "build_status":
                return HandleBuildStatus(request);
            case "open_test_results":
                return HandleOpenTestResults(request);
            case "scene_load":
            case "open_scene":
                return HandleSceneLoad(request);
            case "scene_create":
                return HandleSceneCreate(request);
            case "scene_save":
            case "save_scene":
                return HandleSceneSave(request);
            case "scene_get_data":
                return HandleSceneGetData(request);
            case "scene_validate":
                return HandleSceneValidate(request);
            case "scene_hierarchy":
                return HandleSceneHierarchy(request);
            case "scene_list_opened":
                return HandleSceneListOpened(request);
            case "scene_set_active":
                return HandleSceneSetActive(request);
            case "scene_unload":
                return HandleSceneUnload(request);
            case "find_gameobjects":
                return HandleFindGameObjects(request);
            case "component_get":
                return HandleComponentGet(request);
            case "component_list":
                return HandleComponentList(request);
            case "list_gameobjects":
                return HandleListGameObjects(request);
            case "gameobject_duplicate":
                return HandleGameObjectDuplicate(request);
            case "get_gameobject":
                return HandleGetGameObject(request);
            case "get_gameobject_full":
                return HandleGetGameObjectFull(request);
            case "assets_find":
                return HandleAssetsFind(request);
            case "assets_get_data":
                return HandleAssetsGetData(request);
            case "assets_create":
                return HandleAssetsCreate(request);
            case "assets_material_create":
                return HandleAssetsMaterialCreate(request);
            case "assets_shader_list_all":
                return HandleAssetsShaderListAll(request);
            case "assets_create_folder":
                return HandleAssetsCreateFolder(request);
            case "assets_copy":
                return HandleAssetsCopy(request);
            case "assets_move":
                return HandleAssetsMove(request);
            case "assets_delete":
                return HandleAssetsDelete(request);
            case "find_asset_references":
                return HandleFindAssetReferences(request);
            case "editor_selection_get":
                return HandleEditorSelectionGet(request);
            case "editor_selection_set":
                return HandleEditorSelectionSet(request);
            case "create_gameobject":
                return HandleCreateGameObject(request);
            case "create_prefab":
                return HandleCreatePrefab(request);
            case "create_prefab_variant":
                return HandleCreatePrefabVariant(request);
            case "instantiate_prefab_in_scene":
                return HandleInstantiatePrefabInScene(request);
            case "delete_gameobject":
                return HandleDeleteGameObject(request);
            case "rename_gameobject":
                return HandleRenameGameObject(request);
            case "parent_gameobject":
                return HandleParentGameObject(request);
            case "set_layer":
                return HandleSetLayer(request);
            case "set_tag":
                return HandleSetTag(request);
            case "tags_layers_list":
                return HandleTagsLayersList(request);
            case "set_transform":
                return HandleSetTransform(request);
            case "manage_component":
                return HandleManageComponent(request);
            case "prefab_hierarchy":
                return HandlePrefabHierarchy(request);
            case "prefab_get_gameobject":
                return HandlePrefabGetGameObject(request);
            case "prefab_set_transform":
                return HandlePrefabSetTransform(request);
            case "prefab_manage_component":
                return HandlePrefabManageComponent(request);
            case "prefab_create_object":
                return HandlePrefabCreateObject(request);
            case "prefab_delete_object":
                return HandlePrefabDeleteObject(request);
            default:
                return SimpleUnityMcpResponse.CreateError(request.requestId, "unknown_command", $"Unknown command '{request.command}'.");
        }
    }

    private static DryRunData BuildDryRunData(SimpleUnityMcpRequest request)
    {
        string command = request?.command ?? string.Empty;
        DryRunPreviewData preview = new DryRunPreviewData
        {
            command = command,
            testFilter = request?.testFilter,
            testNames = request?.testNames,
            groupNames = request?.groupNames,
            categoryNames = request?.categoryNames,
            assemblyNames = request?.assemblyNames,
            scenePath = request?.scenePath,
            prefabPath = request?.prefabPath,
            targetPath = request?.targetPath,
            pathsCsv = request?.pathsCsv,
            parentPath = request?.parentPath,
            name = request?.name,
            primitiveType = request?.primitiveType,
            action = request?.action,
            componentType = request?.componentType,
            propertyName = request?.propertyName,
            value = request?.value,
            layer = request?.layer,
            tagName = request?.tagName,
            outputPath = request?.outputPath,
            superSize = request?.superSize ?? 0,
            buildTarget = request?.buildTarget,
            buildScenes = request?.buildScenes,
            developmentBuild = request?.developmentBuild ?? false,
            allowDebugging = request?.allowDebugging ?? false,
            cleanBuild = request?.cleanBuild ?? false,
            assetPath = request?.assetPath,
            content = request?.content,
            overwrite = request?.overwrite ?? false,
            shaderName = request?.shaderName,
            joinCode = request?.joinCode,
            recursive = request?.recursive ?? false,
            includePackages = request?.includePackages ?? false,
            includeDependencies = request?.includeDependencies ?? false,
            mode = request?.mode,
            playModeConfig = request?.playModeConfig,
            includePerformanceTests = request?.includePerformanceTests ?? false,
            captureId = request?.captureId,
            baseSnapshotId = request?.baseSnapshotId,
            targetSnapshotId = request?.targetSnapshotId
        };

        string[] affectedPaths = EstimateDryRunAffectedPaths(request);
        string plannedOperation = BuildDryRunPlannedOperation(request);

        DryRunData data = new DryRunData
        {
            dryRun = true,
            command = command,
            isMutationCommand = true,
            note = "Dry-run mode: mutation command was not executed.",
            plannedOperation = plannedOperation,
            estimatedAffectedPaths = affectedPaths,
            previewJson = JsonUtility.ToJson(preview)
        };

        return data;
    }

    private static string BuildDryRunPlannedOperation(SimpleUnityMcpRequest request)
    {
        string command = NormalizeCommandKey(request?.command);
        switch (command)
        {
            case "refresh":
                return $"Would refresh AssetDatabase (compile={request.compile}, waitForReady={request.waitForReady}).";
            case "play_start":
                return string.IsNullOrWhiteSpace(request.playModeConfig)
                    ? "Would enter Unity default solo play mode."
                    : $"Would start Play Mode Framework configuration '{request.playModeConfig}'.";
            case "play_stop":
                return "Would exit Unity play mode.";
            case "play_pause":
                return $"Would change pause state (mode={request.mode ?? "toggle"}).";
            case "play_step":
                return "Would advance play mode by one frame.";
            case "input_sequence_start":
                return "Would start queued input sequence playback in play mode.";
            case "input_sequence_status":
                return "Would read input sequence playback status.";
            case "input_sequence_cancel":
                return "Would cancel active input sequence playback.";
            case "devtools_toggle_f3":
                return "Would toggle DevTools F3 mouse override state.";
            case "devtools_toggle_f4":
                return "Would toggle DevTools F4 balance panel visibility.";
            case "net_start_host":
                return "Would request host relay session start.";
            case "net_start_client":
                return "Would request client relay session start.";
            case "net_shutdown":
                return "Would shutdown active network session.";
            case "profiler_capture_start":
                return $"Would start editor profiler capture (maxFrames={(request.maxCount > 0 ? request.maxCount : 1200)}).";
            case "profiler_capture_stop":
                return "Would stop active editor profiler capture.";
            case "profiler_frame_details":
                return $"Would read profiler frame details (captureId='{request.captureId}', sampleIndex={request.sampleIndex}, frameIndex={request.frameIndex}, threadIndex={request.threadIndex}).";
            case "memory_snapshot":
                return string.IsNullOrWhiteSpace(request.outputPath)
                    ? "Would capture in-memory memory snapshot."
                    : $"Would capture memory snapshot and write JSON to '{request.outputPath}'.";
            case "clear_console":
                return "Would clear Unity editor console.";
            case "capture_game_view":
                return $"Would capture Game view screenshot to '{request.outputPath}'.";
            case "run_tests":
                return $"Would start Unity test run (mode={request.mode ?? "EditMode"}, includePerformanceTests={(request.includePerformanceTests ? "true" : "false")}).";
            case "run_tests_filtered":
                return $"Would start filtered Unity test run (mode={request.mode ?? "EditMode"}, includePerformanceTests={(request.includePerformanceTests ? "true" : "false")}, filters={BuildTestFilterSummary(request)}).";
            case "build_player":
                return $"Would build player target '{(string.IsNullOrWhiteSpace(request.buildTarget) ? "StandaloneWindows64" : request.buildTarget)}' to '{request.outputPath}'.";
            case "scene_load":
            case "open_scene":
                return $"Would load scene '{request.scenePath}'.";
            case "scene_create":
                return $"Would create scene asset '{request.scenePath}'.";
            case "scene_save":
            case "save_scene":
                return string.IsNullOrWhiteSpace(request.scenePath)
                    ? "Would save current active scene."
                    : $"Would save current active scene to '{request.scenePath}'.";
            case "scene_get_data":
                return string.IsNullOrWhiteSpace(request.scenePath)
                    ? "Would read active-scene root-object data."
                    : $"Would read scene root-object data for '{request.scenePath}'.";
            case "scene_validate":
                return string.IsNullOrWhiteSpace(request.scenePath)
                    ? "Would validate active loaded scene."
                    : $"Would validate open scene '{request.scenePath}'.";
            case "scene_set_active":
                return $"Would set active scene to '{request.scenePath}'.";
            case "scene_unload":
                return $"Would unload open scene '{request.scenePath}'.";
            case "gameobject_duplicate":
                return $"Would duplicate GameObject '{request.targetPath}'.";
            case "assets_get_data":
                return $"Would read asset metadata for '{request.assetPath}'.";
            case "assets_shader_list_all":
                return $"Would list shaders filtered by '{request.searchTerm}'.";
            case "component_get":
                return $"Would read component '{request.componentType}' on '{request.targetPath}'.";
            case "component_list":
                return $"Would list component types filtered by '{request.searchTerm}'.";
            case "tags_layers_list":
                return "Would list Unity tags and layers.";
            case "assets_create":
                return $"Would create asset '{request.assetPath}' (overwrite={request.overwrite}).";
            case "assets_material_create":
                return $"Would create material '{request.outputPath}' using shader '{(string.IsNullOrWhiteSpace(request.shaderName) ? "Standard" : request.shaderName)}'.";
            case "assets_create_folder":
                return $"Would create folder '{request.name}' under '{request.parentPath}'.";
            case "assets_copy":
                return $"Would copy asset from '{request.assetPath}' to '{request.outputPath}'.";
            case "assets_move":
                return $"Would move asset from '{request.assetPath}' to '{request.outputPath}'.";
            case "assets_delete":
                return $"Would delete asset '{request.assetPath}'.";
            case "editor_selection_set":
                return "Would update current Unity editor selection.";
            case "create_gameobject":
                return $"Would create GameObject '{request.name}' under '{request.parentPath}'.";
            case "create_prefab":
                return $"Would create prefab from '{request.targetPath}' at '{request.outputPath}'.";
            case "create_prefab_variant":
                return $"Would create prefab variant from '{request.prefabPath}' at '{request.outputPath}'.";
            case "instantiate_prefab_in_scene":
                return $"Would instantiate prefab '{request.prefabPath}' under '{request.parentPath}'.";
            case "delete_gameobject":
                return $"Would delete GameObject '{request.targetPath}'.";
            case "rename_gameobject":
                return $"Would rename GameObject '{request.targetPath}' to '{request.name}'.";
            case "parent_gameobject":
                return $"Would reparent GameObject '{request.targetPath}' under '{request.parentPath}'.";
            case "set_layer":
                return $"Would set layer '{request.layer}' on '{request.targetPath}'.";
            case "set_tag":
                return $"Would set tag '{request.tagName}' on '{request.targetPath}'.";
            case "set_transform":
                return $"Would set transform on target '{request.targetPath}'.";
            case "manage_component":
                return $"Would manage component (action={request.action}) on '{request.targetPath}'.";
            case "prefab_set_transform":
                return $"Would set prefab transform on '{request.targetPath}' in '{request.prefabPath}'.";
            case "prefab_manage_component":
                return $"Would manage prefab component (action={request.action}) on '{request.targetPath}' in '{request.prefabPath}'.";
            case "prefab_create_object":
                return $"Would create prefab object '{request.name}' under '{request.parentPath}' in '{request.prefabPath}'.";
            case "prefab_delete_object":
                return $"Would delete prefab object '{request.targetPath}' in '{request.prefabPath}'.";
            default:
                return $"Would execute mutating command '{request?.command}'.";
        }
    }

    private static string[] EstimateDryRunAffectedPaths(SimpleUnityMcpRequest request)
    {
        List<string> paths = new List<string>(3);
        string command = NormalizeCommandKey(request?.command);

        switch (command)
        {
            case "scene_load":
            case "scene_create":
            case "scene_save":
            case "open_scene":
            case "save_scene":
            case "scene_set_active":
            case "scene_unload":
            case "scene_get_data":
            case "scene_validate":
                AddIfNotEmpty(paths, request?.scenePath);
                break;
            case "gameobject_duplicate":
                AddIfNotEmpty(paths, request?.targetPath);
                AddIfNotEmpty(paths, request?.parentPath);
                break;
            case "assets_get_data":
                AddIfNotEmpty(paths, request?.assetPath);
                break;
            case "assets_create":
                AddIfNotEmpty(paths, request?.assetPath);
                break;
            case "assets_material_create":
                AddIfNotEmpty(paths, request?.outputPath);
                break;
            case "component_get":
                AddIfNotEmpty(paths, request?.targetPath);
                AddIfNotEmpty(paths, request?.componentType);
                break;
            case "component_list":
            case "assets_shader_list_all":
            case "tags_layers_list":
                AddIfNotEmpty(paths, request?.searchTerm);
                break;
            case "capture_game_view":
                AddIfNotEmpty(paths, request?.outputPath);
                break;
            case "net_start_host":
            case "net_start_client":
            case "net_shutdown":
                AddIfNotEmpty(paths, "<network-session>");
                break;
            case "input_sequence_start":
            case "input_sequence_status":
            case "input_sequence_cancel":
                AddIfNotEmpty(paths, "<input-sequence>");
                AddIfNotEmpty(paths, request?.sequenceId);
                break;
            case "devtools_toggle_f3":
            case "devtools_toggle_f4":
                AddIfNotEmpty(paths, "<devtools>");
                break;
            case "profiler_capture_start":
            case "profiler_capture_stop":
                AddIfNotEmpty(paths, "<profiler-capture>");
                break;
            case "memory_snapshot":
                AddIfNotEmpty(paths, "<memory-snapshots>");
                AddIfNotEmpty(paths, request?.outputPath);
                break;
            case "run_tests":
            case "run_tests_filtered":
                AddIfNotEmpty(paths, "<test-runner>");
                break;
            case "build_player":
                AddIfNotEmpty(paths, request?.outputPath);
                AddIfNotEmpty(paths, "<build-output>");
                break;
            case "assets_create_folder":
                AddIfNotEmpty(paths, request?.parentPath);
                AddIfNotEmpty(paths, request?.name);
                break;
            case "assets_copy":
            case "assets_move":
                AddIfNotEmpty(paths, request?.assetPath);
                AddIfNotEmpty(paths, request?.outputPath);
                break;
            case "assets_delete":
                AddIfNotEmpty(paths, request?.assetPath);
                break;
            case "editor_selection_set":
                AddIfNotEmpty(paths, request?.targetPath);
                AddIfNotEmpty(paths, request?.pathsCsv);
                break;
            case "create_gameobject":
                string sceneParent = string.IsNullOrWhiteSpace(request?.parentPath) ? "<scene-root>" : request.parentPath.Trim();
                string sceneName = string.IsNullOrWhiteSpace(request?.name) ? "<new-object>" : request.name.Trim();
                AddIfNotEmpty(paths, $"{sceneParent}/{sceneName}");
                break;
            case "create_prefab":
                AddIfNotEmpty(paths, request?.targetPath);
                AddIfNotEmpty(paths, request?.outputPath);
                break;
            case "create_prefab_variant":
                AddIfNotEmpty(paths, request?.prefabPath);
                AddIfNotEmpty(paths, request?.outputPath);
                break;
            case "instantiate_prefab_in_scene":
                AddIfNotEmpty(paths, request?.prefabPath);
                string instParent = string.IsNullOrWhiteSpace(request?.parentPath) ? "<scene-root>" : request.parentPath.Trim();
                string instName = string.IsNullOrWhiteSpace(request?.name) ? "<prefab-instance>" : request.name.Trim();
                AddIfNotEmpty(paths, $"{instParent}/{instName}");
                break;
            case "delete_gameobject":
            case "rename_gameobject":
            case "parent_gameobject":
            case "set_layer":
            case "set_tag":
            case "set_transform":
            case "manage_component":
                AddIfNotEmpty(paths, request?.targetPath);
                AddIfNotEmpty(paths, request?.parentPath);
                break;
            case "prefab_set_transform":
            case "prefab_manage_component":
            case "prefab_delete_object":
                AddIfNotEmpty(paths, request?.prefabPath);
                AddIfNotEmpty(paths, request?.targetPath);
                break;
            case "prefab_create_object":
                AddIfNotEmpty(paths, request?.prefabPath);
                string parent = string.IsNullOrWhiteSpace(request?.parentPath) ? "<prefab-root>" : request.parentPath.Trim();
                string name = string.IsNullOrWhiteSpace(request?.name) ? "<new-object>" : request.name.Trim();
                AddIfNotEmpty(paths, $"{parent}/{name}");
                break;
            default:
                AddIfNotEmpty(paths, request?.prefabPath);
                AddIfNotEmpty(paths, request?.targetPath);
                break;
        }

        if (paths.Count == 0)
        {
            paths.Add("<unknown>");
        }

        return paths.ToArray();
    }

    private static void AddIfNotEmpty(List<string> values, string value)
    {
        if (values == null || string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        string trimmed = value.Trim();
        for (int i = 0; i < values.Count; i++)
        {
            if (string.Equals(values[i], trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }

        values.Add(trimmed);
    }

}
