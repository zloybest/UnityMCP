using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Reflection;
using System.Text;
using System.Threading;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEditor.SceneManagement;
using UnityEditor.TestTools.TestRunner.Api;
using UnityEngine;
using UnityEngine.SceneManagement;

public static partial class UnityMCPServer
{
    private static void WriteRawResponse(UnityMcpHttpContext context, string body, int statusCode, string contentType)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(body ?? string.Empty);
        context.Response.StatusCode = statusCode;
        context.Response.KeepAlive = false;
        context.Response.ContentType = string.IsNullOrWhiteSpace(contentType) ? "application/json" : contentType;
        context.Response.ContentEncoding = Encoding.UTF8;
        context.Response.ContentLength64 = bytes.Length;

        context.WriteResponse(bytes);
    }

    private static void WriteNoContentResponse(UnityMcpHttpContext context, int statusCode)
    {
        context.Response.StatusCode = statusCode;
        context.Response.KeepAlive = false;
        context.Response.ContentLength64 = 0;
        context.WriteResponse(Array.Empty<byte>());
    }

    private static void WriteResponse(UnityMcpHttpContext context, SimpleUnityMcpResponse response, int statusCode)
    {
        WriteRawResponse(context, JsonUtility.ToJson(response), statusCode, "application/json");
    }

    private static int GetHttpStatusCode(SimpleUnityMcpResponse response)
    {
        if (response == null)
        {
            return 500;
        }

        if (response.success)
        {
            return 200;
        }

        switch (response.errorCode)
        {
            case "unauthorized":
                return 401;
            case "not_found":
                return 404;
            case "read_only":
            case "needs_confirmation":
                return 403;
            case "conflict":
            case "busy":
            case "compilation_failed":
                return 409;
            case "timeout":
                return 504;
            case "internal_error":
                return 500;
            case "validation_error":
            case "unknown_command":
            default:
                return 400;
        }
    }

    private static bool ValidateAuth(SimpleUnityMcpRequest request, out string error)
    {
        string configuredToken = cachedAuthToken;
        if (string.IsNullOrWhiteSpace(configuredToken))
        {
            error = string.Empty;
            return true;
        }

        if (!string.Equals(configuredToken, request.authToken ?? string.Empty, StringComparison.Ordinal))
        {
            error = "Invalid or missing auth token.";
            return false;
        }

        error = string.Empty;
        return true;
    }

    private static bool ValidateMutationPolicy(SimpleUnityMcpRequest request, out string errorCode, out string error)
    {
        errorCode = string.Empty;
        error = string.Empty;

        if (request == null || !IsMutationCommand(request.command))
        {
            return true;
        }

        if (request.dryRun)
        {
            return true;
        }

        switch (mutationPolicy)
        {
            case MutationPolicy.AllowAll:
                return true;
            case MutationPolicy.ReadOnly:
                errorCode = "read_only";
                error = $"Command '{request.command}' is blocked by read-only mutation policy.";
                return false;
            case MutationPolicy.ConfirmWrite:
                string commandKey = NormalizeCommandKey(request.command);
                if (!string.IsNullOrEmpty(commandKey) && confirmWriteAllowlist.Contains(commandKey))
                {
                    return true;
                }

                if (request.confirmWrite)
                {
                    return true;
                }

                errorCode = "needs_confirmation";
                error = $"Command '{request.command}' requires confirmWrite=true under confirm-write policy.";
                return false;
            default:
                return true;
        }
    }

    private static bool IsMutationCommand(string command)
    {
        switch (NormalizeCommandKey(command))
        {
            case "refresh":
            case "play_start":
            case "play_stop":
            case "play_pause":
            case "play_step":
            case "input_sequence_start":
            case "input_sequence_cancel":
            case "devtools_toggle_f3":
            case "devtools_toggle_f4":
            case "net_start_host":
            case "net_start_client":
            case "net_shutdown":
            case "profiler_capture_start":
            case "profiler_capture_stop":
            case "memory_snapshot":
            case "clear_console":
            case "capture_game_view":
            case "run_tests":
            case "run_tests_filtered":
            case "build_player":
            case "scene_load":
            case "scene_create":
            case "scene_save":
            case "open_scene":
            case "save_scene":
            case "scene_set_active":
            case "scene_unload":
            case "assets_create":
            case "assets_material_create":
            case "assets_create_folder":
            case "assets_copy":
            case "assets_move":
            case "assets_delete":
            case "editor_selection_set":
            case "gameobject_duplicate":
            case "create_gameobject":
            case "create_prefab":
            case "create_prefab_variant":
            case "instantiate_prefab_in_scene":
            case "delete_gameobject":
            case "rename_gameobject":
            case "parent_gameobject":
            case "set_layer":
            case "set_tag":
            case "set_transform":
            case "manage_component":
            case "prefab_set_transform":
            case "prefab_manage_component":
            case "prefab_create_object":
            case "prefab_delete_object":
                return true;
            default:
                return false;
        }
    }

    private static string NormalizeCommandKey(string command)
    {
        return string.IsNullOrWhiteSpace(command) ? string.Empty : command.Trim().ToLowerInvariant();
    }

    private static void RefreshAuthTokenCache()
    {
        if (!IsMainUnityThread())
        {
            return;
        }

        cachedAuthToken = EditorPrefs.GetString(AuthTokenEditorPrefsKey, string.Empty);
    }

    private static void RefreshPolicyAndJournalCache()
    {
        if (!IsMainUnityThread())
        {
            return;
        }

        journalEnabled = EditorPrefs.GetBool(JournalEnabledEditorPrefsKey, true);
        journalMaxBytes = Mathf.Clamp(EditorPrefs.GetInt(JournalMaxBytesEditorPrefsKey, 5 * 1024 * 1024), 64 * 1024, 200 * 1024 * 1024);
        journalRotateDaily = EditorPrefs.GetBool(JournalRotateDailyEditorPrefsKey, true);
        string policyText = EditorPrefs.GetString(MutationPolicyEditorPrefsKey, MutationPolicy.AllowAll.ToString());
        if (!Enum.TryParse(policyText, true, out MutationPolicy parsed))
        {
            parsed = MutationPolicy.AllowAll;
        }

        mutationPolicy = parsed;
        confirmWriteAllowlist = ParseCommandAllowlist(EditorPrefs.GetString(ConfirmWriteAllowlistEditorPrefsKey, string.Empty));
    }

    private static HashSet<string> ParseCommandAllowlist(string csv)
    {
        HashSet<string> values = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(csv))
        {
            return values;
        }

        string[] parts = csv.Split(new[] { ',', ';', '\n', '\r', '\t', ' ' }, StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < parts.Length; i++)
        {
            string normalized = NormalizeCommandKey(parts[i]);
            if (!string.IsNullOrEmpty(normalized))
            {
                values.Add(normalized);
            }
        }

        return values;
    }

    private static void WriteJournalEntry(SimpleUnityMcpRequest request, SimpleUnityMcpResponse response, int statusCode, long startedUnixMs, bool idempotentReplay)
    {
        if (!journalEnabled)
        {
            return;
        }

        try
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            JournalEntryData entry = new JournalEntryData
            {
                utc = DateTime.UtcNow.ToString("o"),
                requestId = request?.requestId ?? string.Empty,
                command = request?.command ?? string.Empty,
                statusCode = statusCode,
                success = response != null && response.success,
                errorCode = response?.errorCode ?? string.Empty,
                error = response?.error ?? string.Empty,
                idempotentReplay = idempotentReplay,
                durationMs = Mathf.Max(0, (int)(now - startedUnixMs))
            };

            string path = GetJournalFilePath();
            string directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
            {
                Directory.CreateDirectory(directory);
            }

            string line = JsonUtility.ToJson(entry);
            lock (JournalSyncRoot)
            {
                RotateJournalIfNeeded(path);
                CleanupOldJournalArchives(path);
                File.AppendAllText(path, line + Environment.NewLine, Encoding.UTF8);
            }
        }
        catch
        {
            // Journal must never break request flow.
        }
    }

    private static string GetJournalFilePath()
    {
        return Path.Combine(Directory.GetCurrentDirectory(), "Logs", "UnityMcpRequests.log");
    }

    private static void RotateJournalIfNeeded(string path)
    {
        if (!File.Exists(path))
        {
            return;
        }

        FileInfo fileInfo = new FileInfo(path);
        bool sizeExceeded = journalMaxBytes > 0 && fileInfo.Length >= journalMaxBytes;
        bool dayChanged = journalRotateDaily && fileInfo.LastWriteTimeUtc.Date < DateTime.UtcNow.Date;
        if (!sizeExceeded && !dayChanged)
        {
            return;
        }

        string directory = Path.GetDirectoryName(path) ?? string.Empty;
        string fileNameNoExt = Path.GetFileNameWithoutExtension(path);
        string extension = Path.GetExtension(path);
        string archiveName = $"{fileNameNoExt}_{DateTime.UtcNow:yyyyMMdd_HHmmss}{extension}";
        string archivePath = Path.Combine(directory, archiveName);
        int suffix = 1;
        while (File.Exists(archivePath))
        {
            archiveName = $"{fileNameNoExt}_{DateTime.UtcNow:yyyyMMdd_HHmmss}_{suffix}{extension}";
            archivePath = Path.Combine(directory, archiveName);
            suffix++;
        }

        File.Move(path, archivePath);
    }

    private static void CleanupOldJournalArchives(string path)
    {
        string directory = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
        {
            return;
        }

        string fileNameNoExt = Path.GetFileNameWithoutExtension(path);
        string extension = Path.GetExtension(path);
        string pattern = $"{fileNameNoExt}_*{extension}";
        string[] archivePaths;
        try
        {
            archivePaths = Directory.GetFiles(directory, pattern, SearchOption.TopDirectoryOnly);
        }
        catch
        {
            return;
        }

        if (archivePaths == null || archivePaths.Length == 0)
        {
            return;
        }

        DateTime retentionThresholdUtc = DateTime.UtcNow.AddDays(-JournalArchiveRetentionDays);
        List<FileInfo> existingArchives = new List<FileInfo>(archivePaths.Length);
        for (int i = 0; i < archivePaths.Length; i++)
        {
            try
            {
                FileInfo info = new FileInfo(archivePaths[i]);
                if (!info.Exists)
                {
                    continue;
                }

                if (info.LastWriteTimeUtc < retentionThresholdUtc)
                {
                    info.Delete();
                    continue;
                }

                existingArchives.Add(info);
            }
            catch
            {
                // Best effort; journal cleanup must not fail requests.
            }
        }

        if (existingArchives.Count <= JournalArchiveMaxFiles)
        {
            return;
        }

        existingArchives.Sort((a, b) => b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc));
        for (int i = JournalArchiveMaxFiles; i < existingArchives.Count; i++)
        {
            try
            {
                existingArchives[i].Delete();
            }
            catch
            {
                // Best effort only.
            }
        }
    }

    private static bool TryGetIdempotentResponse(SimpleUnityMcpRequest request, out SimpleUnityMcpResponse response)
    {
        response = null;
        if (string.IsNullOrWhiteSpace(request.idempotencyKey))
        {
            return false;
        }

        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        string key = request.idempotencyKey.Trim();
        lock (IdempotencySyncRoot)
        {
            CleanupIdempotencyRecordsLocked(now);
            if (!IdempotencyRecords.TryGetValue(key, out IdempotencyRecord record))
            {
                return false;
            }

            if (!string.Equals(record.command, request.command, StringComparison.OrdinalIgnoreCase))
            {
                response = SimpleUnityMcpResponse.CreateError(request.requestId, "conflict", $"Idempotency key '{key}' was already used for command '{record.command}'.");
                return true;
            }

            response = record.response.CloneForRequest(request.requestId);
            return true;
        }
    }

    private static void StoreIdempotentResponse(SimpleUnityMcpRequest request, SimpleUnityMcpResponse response)
    {
        if (response == null || string.IsNullOrWhiteSpace(request.idempotencyKey))
        {
            return;
        }

        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        string key = request.idempotencyKey.Trim();
        lock (IdempotencySyncRoot)
        {
            CleanupIdempotencyRecordsLocked(now);
            IdempotencyRecords[key] = new IdempotencyRecord
            {
                key = key,
                command = request.command ?? string.Empty,
                createdUnixMs = now,
                response = response.CloneForRequest(request.requestId)
            };

            if (IdempotencyRecords.Count > MaxStoredIdempotencyRecords)
            {
                TrimIdempotencyRecordsLocked();
            }
        }
    }

    private static void CleanupIdempotencyRecordsLocked(long nowUnixMs)
    {
        List<string> removeKeys = null;
        foreach (KeyValuePair<string, IdempotencyRecord> pair in IdempotencyRecords)
        {
            if (nowUnixMs - pair.Value.createdUnixMs <= IdempotencyTtlMs)
            {
                continue;
            }

            if (removeKeys == null)
            {
                removeKeys = new List<string>();
            }

            removeKeys.Add(pair.Key);
        }

        if (removeKeys == null)
        {
            return;
        }

        for (int i = 0; i < removeKeys.Count; i++)
        {
            IdempotencyRecords.Remove(removeKeys[i]);
        }
    }

    private static void TrimIdempotencyRecordsLocked()
    {
        if (IdempotencyRecords.Count <= MaxStoredIdempotencyRecords)
        {
            return;
        }

        List<IdempotencyRecord> records = new List<IdempotencyRecord>(IdempotencyRecords.Values);
        records.Sort((a, b) => b.createdUnixMs.CompareTo(a.createdUnixMs));
        for (int i = MaxStoredIdempotencyRecords; i < records.Count; i++)
        {
            IdempotencyRecords.Remove(records[i].key);
        }
    }

    private sealed class MainThreadJob
    {
        public readonly SimpleUnityMcpRequest request;
        public readonly ManualResetEventSlim completed;
        public SimpleUnityMcpResponse response;

        public MainThreadJob(SimpleUnityMcpRequest requestValue)
        {
            request = requestValue;
            completed = new ManualResetEventSlim(false);
        }
    }
}
