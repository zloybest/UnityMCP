using System;
using System.Collections.Generic;
using System.Globalization;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using UnityEditor;
using UnityEditorInternal;
using UnityEngine;
using UnityEngine.Profiling;

public static partial class UnityMCPServer
{
    private static readonly object PerformanceSyncRoot = new object();
    private static ProfilerCaptureSessionState activeProfilerCapture;
    private static ProfilerCaptureSessionState lastProfilerCapture;
    private static readonly Dictionary<string, MemorySnapshotData> MemorySnapshotsById = new Dictionary<string, MemorySnapshotData>(StringComparer.OrdinalIgnoreCase);
    private static readonly List<string> MemorySnapshotOrder = new List<string>(64);
    private const int MaxStoredMemorySnapshots = 40;
    private static ProfilerFrameReflectionCache profilerFrameReflectionCache;
    private static int latestRecordedProfilerFrameIndex = -1;

    private static SimpleUnityMcpResponse HandleProfilerCaptureStart(SimpleUnityMcpRequest request)
    {
        int maxFrames = Mathf.Clamp(request.maxCount > 0 ? request.maxCount : 1200, 32, 20000);
        lock (PerformanceSyncRoot)
        {
            if (activeProfilerCapture != null)
            {
                return SimpleUnityMcpResponse.CreateError(request.requestId, "busy", $"Profiler capture is already active: {activeProfilerCapture.captureId}");
            }

            ReadMemoryCounters(
                out long gcTotalMemoryBytes,
                out int gcCollectionCount0,
                out int gcCollectionCount1,
                out int gcCollectionCount2,
                out long monoUsedBytes,
                out long totalAllocatedBytes);

            bool profilerWasEnabled = Profiler.enabled;
            bool profilerDriverWasEnabled = ProfilerDriver.enabled;
            bool profilerDriverProfileEditor = ProfilerDriver.profileEditor;
            try
            {
                Profiler.enabled = true;
                ProfilerDriver.enabled = true;
                ProfilerDriver.profileEditor = true;
            }
            catch (Exception ex)
            {
                return SimpleUnityMcpResponse.CreateError(request.requestId, "internal_error", $"Failed to enable profiler capture: {ex.Message}");
            }

            ProfilerCaptureSessionState capture = new ProfilerCaptureSessionState
            {
                captureId = Guid.NewGuid().ToString("N"),
                startedUtc = DateTime.UtcNow.ToString("o"),
                startedEditorTimeSeconds = EditorApplication.timeSinceStartup,
                lastSampleEditorTimeSeconds = EditorApplication.timeSinceStartup,
                lastGcTotalMemoryBytes = gcTotalMemoryBytes,
                lastGcCollectionCount0 = gcCollectionCount0,
                lastGcCollectionCount1 = gcCollectionCount1,
                lastGcCollectionCount2 = gcCollectionCount2,
                lastMonoUsedBytes = monoUsedBytes,
                lastTotalAllocatedBytes = totalAllocatedBytes,
                nextSampleIndex = 0,
                maxFrames = maxFrames,
                profilerWasEnabledBeforeStart = profilerWasEnabled,
                profilerDriverWasEnabledBeforeStart = profilerDriverWasEnabled,
                profilerDriverProfileEditorBeforeStart = profilerDriverProfileEditor
            };

            latestRecordedProfilerFrameIndex = ProfilerDriver.lastFrameIndex;
            activeProfilerCapture = capture;
            lastProfilerCapture = capture;
            EditorApplication.update -= OnProfilerCaptureEditorUpdate;
            EditorApplication.update += OnProfilerCaptureEditorUpdate;
            ProfilerDriver.NewProfilerFrameRecorded -= OnProfilerDriverNewFrameRecorded;
            ProfilerDriver.NewProfilerFrameRecorded += OnProfilerDriverNewFrameRecorded;

            ProfilerCaptureStartData data = new ProfilerCaptureStartData
            {
                started = true,
                captureId = capture.captureId,
                utc = capture.startedUtc,
                maxFrames = maxFrames,
                samplesCaptured = capture.samples.Count,
                profilerEnabled = Profiler.enabled,
                profilerWasEnabledBefore = profilerWasEnabled
            };

            return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(data));
        }
    }

    private static SimpleUnityMcpResponse HandleProfilerCaptureStop(SimpleUnityMcpRequest request)
    {
        lock (PerformanceSyncRoot)
        {
            if (activeProfilerCapture == null)
            {
                return SimpleUnityMcpResponse.CreateError(request.requestId, "not_found", "Profiler capture is not active.");
            }

            TryAppendProfilerSample(activeProfilerCapture);
            ProfilerCaptureSessionState capture = activeProfilerCapture;
            activeProfilerCapture = null;
            lastProfilerCapture = capture;
            EditorApplication.update -= OnProfilerCaptureEditorUpdate;
            ProfilerDriver.NewProfilerFrameRecorded -= OnProfilerDriverNewFrameRecorded;

            bool restoredToPrevious = false;
            try
            {
                Profiler.enabled = capture.profilerWasEnabledBeforeStart;
                ProfilerDriver.profileEditor = capture.profilerDriverProfileEditorBeforeStart;
                ProfilerDriver.enabled = capture.profilerDriverWasEnabledBeforeStart;
                restoredToPrevious = true;
            }
            catch
            {
                restoredToPrevious = false;
            }

            ProfilerCaptureStopData data = new ProfilerCaptureStopData
            {
                stopped = true,
                captureId = capture.captureId,
                utc = DateTime.UtcNow.ToString("o"),
                samplesCaptured = capture.samples.Count,
                durationSeconds = Mathf.Max(0f, (float)(EditorApplication.timeSinceStartup - capture.startedEditorTimeSeconds)),
                profilerEnabled = Profiler.enabled,
                profilerRestoredToPrevious = restoredToPrevious
            };

            return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(data));
        }
    }

    private static SimpleUnityMcpResponse HandleProfilerWorstCpuFrames(SimpleUnityMcpRequest request)
    {
        return HandleProfilerWorstFrames(request, "cpu");
    }

    private static SimpleUnityMcpResponse HandleProfilerFrameDetails(SimpleUnityMcpRequest request)
    {
        int requestedSampleIndex = request.sampleIndex;
        int requestedFrameIndex = request.frameIndex;
        int requestedThreadIndex = request.threadIndex;
        int maxDepth = Mathf.Clamp(request.depth > 0 ? request.depth : 6, 1, 32);
        int maxSamples = Mathf.Clamp(request.count > 0 ? request.count : 200, 1, 2000);

        ProfilerFrameSampleData frameSample = null;
        string captureId = string.Empty;
        bool captureActive = false;
        bool resolvedViaCaptureSample = false;
        int resolvedProfilerFrameIndex = -1;

        lock (PerformanceSyncRoot)
        {
            bool needsCapture = requestedSampleIndex >= 0 || !string.IsNullOrWhiteSpace(request.captureId) || requestedFrameIndex < 0;
            if (needsCapture)
            {
                if (!TryResolveCaptureForRead(request.captureId, out ProfilerCaptureSessionState capture, out string resolveError))
                {
                    return SimpleUnityMcpResponse.CreateError(request.requestId, "not_found", resolveError);
                }

                captureId = capture.captureId ?? string.Empty;
                captureActive = ReferenceEquals(capture, activeProfilerCapture);

                if (requestedSampleIndex >= 0)
                {
                    ProfilerFrameSampleData matched = null;
                    for (int i = capture.samples.Count - 1; i >= 0; i--)
                    {
                        if (capture.samples[i] != null && capture.samples[i].sampleIndex == requestedSampleIndex)
                        {
                            matched = capture.samples[i];
                            break;
                        }
                    }

                    if (matched == null)
                    {
                        return SimpleUnityMcpResponse.CreateError(request.requestId, "not_found", $"Profiler sample not found: {requestedSampleIndex}");
                    }

                    frameSample = CloneProfilerFrameSample(matched);
                    if (frameSample.profilerFrameIndex >= 0)
                    {
                        resolvedProfilerFrameIndex = frameSample.profilerFrameIndex;
                        resolvedViaCaptureSample = true;
                    }
                }
                else if (capture.samples.Count > 0)
                {
                    frameSample = CloneProfilerFrameSample(capture.samples[capture.samples.Count - 1]);
                    if (requestedFrameIndex < 0 && frameSample != null && frameSample.profilerFrameIndex >= 0)
                    {
                        resolvedProfilerFrameIndex = frameSample.profilerFrameIndex;
                        resolvedViaCaptureSample = true;
                    }
                }
            }
        }

        if (requestedFrameIndex >= 0)
        {
            resolvedProfilerFrameIndex = requestedFrameIndex;
            resolvedViaCaptureSample = false;
        }
        else if (resolvedProfilerFrameIndex < 0 && !TryGetLatestProfilerFrameIndex(out resolvedProfilerFrameIndex, out string latestFrameError))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "not_found", latestFrameError);
        }

        if (resolvedProfilerFrameIndex < 0)
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "not_found", "No Unity profiler frame index could be resolved.");
        }

        if (!TryEnumerateProfilerThreads(resolvedProfilerFrameIndex, out List<ProfilerThreadSnapshot> threads, out string threadError))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "internal_error", threadError);
        }

        if (threads.Count == 0)
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "not_found", $"No profiler thread data found for frame {resolvedProfilerFrameIndex}.");
        }

        int selectedThreadListIndex = ResolveProfilerThreadSelection(threads, requestedThreadIndex);
        if (selectedThreadListIndex < 0 || selectedThreadListIndex >= threads.Count)
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "not_found", $"Profiler thread index not found for frame {resolvedProfilerFrameIndex}: {requestedThreadIndex}");
        }

        ProfilerThreadSnapshot selectedThread = threads[selectedThreadListIndex];
        int remainingNodes = maxSamples;
        bool truncated = false;
        List<ProfilerFrameNodeData> rootSamples = new List<ProfilerFrameNodeData>(1);

        try
        {
            if (selectedThread.sampleCount > 0)
            {
                BuildProfilerSampleNodeTree(
                    selectedThread,
                    0,
                    0,
                    maxDepth,
                    ref remainingNodes,
                    ref truncated,
                    out ProfilerFrameNodeData rootNode);

                if (rootNode != null)
                {
                    rootSamples.Add(rootNode);
                }
            }
        }
        finally
        {
            DisposeProfilerThreads(threads);
        }

        ProfilerFrameThreadData[] threadData = new ProfilerFrameThreadData[threads.Count];
        for (int i = 0; i < threads.Count; i++)
        {
            threadData[i] = new ProfilerFrameThreadData
            {
                threadIndex = threads[i].threadIndex,
                threadId = threads[i].threadId,
                threadName = threads[i].threadName ?? string.Empty,
                threadGroupName = threads[i].threadGroupName ?? string.Empty,
                sampleCount = threads[i].sampleCount,
                selected = i == selectedThreadListIndex
            };
        }

        ProfilerFrameDetailsData data = new ProfilerFrameDetailsData
        {
            captureId = captureId,
            captureActive = captureActive,
            requestedSampleIndex = requestedSampleIndex,
            requestedFrameIndex = requestedFrameIndex,
            resolvedProfilerFrameIndex = resolvedProfilerFrameIndex,
            resolvedViaCaptureSample = resolvedViaCaptureSample,
            selectedThreadIndex = selectedThread.threadIndex,
            selectedThreadId = selectedThread.threadId,
            selectedThreadName = selectedThread.threadName ?? string.Empty,
            selectedThreadGroupName = selectedThread.threadGroupName ?? string.Empty,
            selectedThreadSampleCount = selectedThread.sampleCount,
            maxDepth = maxDepth,
            maxSamples = maxSamples,
            truncated = truncated,
            returnedNodeCount = maxSamples - remainingNodes,
            frameSample = frameSample,
            threads = threadData,
            rootSamples = rootSamples.ToArray()
        };

        return SimpleUnityMcpResponse.CreateSuccess(request.requestId, BuildProfilerFrameDetailsJson(data));
    }

    private static string BuildProfilerFrameDetailsJson(ProfilerFrameDetailsData data)
    {
        StringBuilder builder = new StringBuilder(16384);
        builder.Append('{');
        AppendJsonProperty(builder, "captureId", data.captureId ?? string.Empty);
        AppendJsonProperty(builder, "captureActive", data.captureActive);
        AppendJsonProperty(builder, "requestedSampleIndex", data.requestedSampleIndex);
        AppendJsonProperty(builder, "requestedFrameIndex", data.requestedFrameIndex);
        AppendJsonProperty(builder, "resolvedProfilerFrameIndex", data.resolvedProfilerFrameIndex);
        AppendJsonProperty(builder, "resolvedViaCaptureSample", data.resolvedViaCaptureSample);
        AppendJsonProperty(builder, "selectedThreadIndex", data.selectedThreadIndex);
        AppendJsonProperty(builder, "selectedThreadId", data.selectedThreadId);
        AppendJsonProperty(builder, "selectedThreadName", data.selectedThreadName ?? string.Empty);
        AppendJsonProperty(builder, "selectedThreadGroupName", data.selectedThreadGroupName ?? string.Empty);
        AppendJsonProperty(builder, "selectedThreadSampleCount", data.selectedThreadSampleCount);
        AppendJsonProperty(builder, "maxDepth", data.maxDepth);
        AppendJsonProperty(builder, "maxSamples", data.maxSamples);
        AppendJsonProperty(builder, "truncated", data.truncated);
        AppendJsonProperty(builder, "returnedNodeCount", data.returnedNodeCount);
        AppendJsonPropertyName(builder, "frameSample");
        AppendProfilerFrameSampleJson(builder, data.frameSample);
        builder.Append(',');
        AppendJsonPropertyName(builder, "threads");
        AppendProfilerFrameThreadsJson(builder, data.threads);
        builder.Append(',');
        AppendJsonPropertyName(builder, "rootSamples");
        AppendProfilerFrameNodesJson(builder, data.rootSamples);
        builder.Append('}');
        return builder.ToString();
    }

    private static void AppendProfilerFrameSampleJson(StringBuilder builder, ProfilerFrameSampleData sample)
    {
        if (sample == null)
        {
            builder.Append("null");
            return;
        }

        builder.Append('{');
        AppendJsonProperty(builder, "sampleIndex", sample.sampleIndex);
        AppendJsonProperty(builder, "frameIndex", sample.frameIndex);
        AppendJsonProperty(builder, "profilerFrameIndex", sample.profilerFrameIndex);
        AppendJsonProperty(builder, "utc", sample.utc ?? string.Empty);
        AppendJsonProperty(builder, "frameTimeMs", sample.frameTimeMs);
        AppendJsonProperty(builder, "gcTotalMemoryBytes", sample.gcTotalMemoryBytes);
        AppendJsonProperty(builder, "gcDeltaBytes", sample.gcDeltaBytes);
        AppendJsonProperty(builder, "gcCollectionsDelta", sample.gcCollectionsDelta);
        AppendJsonProperty(builder, "monoUsedBytes", sample.monoUsedBytes);
        AppendJsonProperty(builder, "monoUsedDeltaBytes", sample.monoUsedDeltaBytes);
        AppendJsonProperty(builder, "totalAllocatedBytes", sample.totalAllocatedBytes);
        AppendJsonProperty(builder, "totalAllocatedDeltaBytes", sample.totalAllocatedDeltaBytes, appendTrailingComma: false);
        builder.Append('}');
    }

    private static void AppendProfilerFrameThreadsJson(StringBuilder builder, ProfilerFrameThreadData[] threads)
    {
        builder.Append('[');
        if (threads != null)
        {
            for (int i = 0; i < threads.Length; i++)
            {
                if (i > 0)
                {
                    builder.Append(',');
                }

                ProfilerFrameThreadData thread = threads[i];
                if (thread == null)
                {
                    builder.Append("null");
                    continue;
                }

                builder.Append('{');
                AppendJsonProperty(builder, "threadIndex", thread.threadIndex);
                AppendJsonProperty(builder, "threadId", thread.threadId);
                AppendJsonProperty(builder, "threadName", thread.threadName ?? string.Empty);
                AppendJsonProperty(builder, "threadGroupName", thread.threadGroupName ?? string.Empty);
                AppendJsonProperty(builder, "sampleCount", thread.sampleCount);
                AppendJsonProperty(builder, "selected", thread.selected, appendTrailingComma: false);
                builder.Append('}');
            }
        }

        builder.Append(']');
    }

    private static void AppendProfilerFrameNodesJson(StringBuilder builder, ProfilerFrameNodeData[] nodes)
    {
        builder.Append('[');
        if (nodes != null)
        {
            for (int i = 0; i < nodes.Length; i++)
            {
                if (i > 0)
                {
                    builder.Append(',');
                }

                AppendProfilerFrameNodeJson(builder, nodes[i]);
            }
        }

        builder.Append(']');
    }

    private static void AppendProfilerFrameNodeJson(StringBuilder builder, ProfilerFrameNodeData node)
    {
        if (node == null)
        {
            builder.Append("null");
            return;
        }

        builder.Append('{');
        AppendJsonProperty(builder, "sampleIndex", node.sampleIndex);
        AppendJsonProperty(builder, "name", node.name ?? string.Empty);
        AppendJsonProperty(builder, "startTimeMs", node.startTimeMs);
        AppendJsonProperty(builder, "durationMs", node.durationMs);
        AppendJsonProperty(builder, "childrenCount", node.childrenCount);
        AppendJsonProperty(builder, "childrenTruncated", node.childrenTruncated);
        AppendJsonPropertyName(builder, "children");
        AppendProfilerFrameNodesJson(builder, node.children);
        builder.Append('}');
    }

    private static void AppendJsonProperty(StringBuilder builder, string propertyName, string value, bool appendTrailingComma = true)
    {
        AppendJsonPropertyName(builder, propertyName);
        AppendJsonString(builder, value);
        if (appendTrailingComma)
        {
            builder.Append(',');
        }
    }

    private static void AppendJsonProperty(StringBuilder builder, string propertyName, bool value, bool appendTrailingComma = true)
    {
        AppendJsonPropertyName(builder, propertyName);
        builder.Append(value ? "true" : "false");
        if (appendTrailingComma)
        {
            builder.Append(',');
        }
    }

    private static void AppendJsonProperty(StringBuilder builder, string propertyName, int value, bool appendTrailingComma = true)
    {
        AppendJsonPropertyName(builder, propertyName);
        builder.Append(value.ToString(CultureInfo.InvariantCulture));
        if (appendTrailingComma)
        {
            builder.Append(',');
        }
    }

    private static void AppendJsonProperty(StringBuilder builder, string propertyName, long value, bool appendTrailingComma = true)
    {
        AppendJsonPropertyName(builder, propertyName);
        builder.Append(value.ToString(CultureInfo.InvariantCulture));
        if (appendTrailingComma)
        {
            builder.Append(',');
        }
    }

    private static void AppendJsonProperty(StringBuilder builder, string propertyName, float value, bool appendTrailingComma = true)
    {
        AppendJsonPropertyName(builder, propertyName);
        if (float.IsNaN(value) || float.IsInfinity(value))
        {
            builder.Append('0');
        }
        else
        {
            builder.Append(value.ToString("R", CultureInfo.InvariantCulture));
        }

        if (appendTrailingComma)
        {
            builder.Append(',');
        }
    }

    private static void AppendJsonPropertyName(StringBuilder builder, string propertyName)
    {
        AppendJsonString(builder, propertyName);
        builder.Append(':');
    }

    private static void AppendJsonString(StringBuilder builder, string value)
    {
        string text = value ?? string.Empty;
        builder.Append('"');
        for (int i = 0; i < text.Length; i++)
        {
            char ch = text[i];
            switch (ch)
            {
                case '\\':
                    builder.Append("\\\\");
                    break;
                case '"':
                    builder.Append("\\\"");
                    break;
                case '\b':
                    builder.Append("\\b");
                    break;
                case '\f':
                    builder.Append("\\f");
                    break;
                case '\n':
                    builder.Append("\\n");
                    break;
                case '\r':
                    builder.Append("\\r");
                    break;
                case '\t':
                    builder.Append("\\t");
                    break;
                default:
                    if (char.IsControl(ch))
                    {
                        builder.Append("\\u");
                        builder.Append(((int)ch).ToString("x4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        builder.Append(ch);
                    }

                    break;
            }
        }

        builder.Append('"');
    }

    private static SimpleUnityMcpResponse HandleProfilerWorstGcFrames(SimpleUnityMcpRequest request)
    {
        return HandleProfilerWorstFrames(request, "gc");
    }

    private static SimpleUnityMcpResponse HandleProfilerWorstFrames(SimpleUnityMcpRequest request, string metric)
    {
        int requestedCount = Mathf.Clamp(request.count > 0 ? request.count : 10, 1, 200);
        ProfilerFrameSampleData[] samples;
        string captureId;
        bool captureActive;

        lock (PerformanceSyncRoot)
        {
            if (!TryResolveCaptureForRead(request.captureId, out ProfilerCaptureSessionState capture, out string resolveError))
            {
                return SimpleUnityMcpResponse.CreateError(request.requestId, "not_found", resolveError);
            }

            if (capture.samples == null || capture.samples.Count == 0)
            {
                return SimpleUnityMcpResponse.CreateError(request.requestId, "not_found", "No profiler samples captured yet.");
            }

            captureId = capture.captureId;
            captureActive = ReferenceEquals(capture, activeProfilerCapture);
            samples = new ProfilerFrameSampleData[capture.samples.Count];
            for (int i = 0; i < capture.samples.Count; i++)
            {
                samples[i] = CloneProfilerFrameSample(capture.samples[i]);
            }
        }

        Array.Sort(samples, (a, b) =>
        {
            if (string.Equals(metric, "gc", StringComparison.Ordinal))
            {
                int gcCollectionsCompare = b.gcCollectionsDelta.CompareTo(a.gcCollectionsDelta);
                if (gcCollectionsCompare != 0)
                {
                    return gcCollectionsCompare;
                }

                int gcDeltaCompare = b.gcDeltaBytes.CompareTo(a.gcDeltaBytes);
                if (gcDeltaCompare != 0)
                {
                    return gcDeltaCompare;
                }
            }
            else
            {
                int cpuCompare = b.frameTimeMs.CompareTo(a.frameTimeMs);
                if (cpuCompare != 0)
                {
                    return cpuCompare;
                }
            }

            int monoDeltaCompare = b.monoUsedDeltaBytes.CompareTo(a.monoUsedDeltaBytes);
            if (monoDeltaCompare != 0)
            {
                return monoDeltaCompare;
            }

            return b.sampleIndex.CompareTo(a.sampleIndex);
        });

        int resultCount = Mathf.Min(requestedCount, samples.Length);
        ProfilerFrameSampleData[] resultFrames = new ProfilerFrameSampleData[resultCount];
        Array.Copy(samples, resultFrames, resultCount);

        ProfilerWorstFramesData data = new ProfilerWorstFramesData
        {
            metric = metric,
            captureId = captureId,
            captureActive = captureActive,
            requestedCount = requestedCount,
            returnedCount = resultCount,
            totalSamples = samples.Length,
            frames = resultFrames
        };

        return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(data));
    }

    private static SimpleUnityMcpResponse HandleMemorySnapshot(SimpleUnityMcpRequest request)
    {
        MemorySnapshotData snapshot = BuildMemorySnapshotData(request.name);

        if (!string.IsNullOrWhiteSpace(request.outputPath))
        {
            if (!TryResolveMemorySnapshotOutputPath(request.outputPath, out string relativePath, out string absolutePath, out string outputError))
            {
                return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", outputError);
            }

            try
            {
                File.WriteAllText(absolutePath, JsonUtility.ToJson(snapshot, true));
            }
            catch (Exception ex)
            {
                return SimpleUnityMcpResponse.CreateError(request.requestId, "internal_error", $"Failed to write memory snapshot: {ex.Message}");
            }

            snapshot.outputPath = relativePath;
            snapshot.outputPathAbsolute = absolutePath;
        }

        lock (PerformanceSyncRoot)
        {
            AddMemorySnapshotRecord(snapshot);
        }

        return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(snapshot));
    }

    private static SimpleUnityMcpResponse HandleMemoryDiff(SimpleUnityMcpRequest request)
    {
        MemorySnapshotData baseSnapshot;
        MemorySnapshotData targetSnapshot;
        string baseId = string.IsNullOrWhiteSpace(request.baseSnapshotId) ? string.Empty : request.baseSnapshotId.Trim();
        string targetId = string.IsNullOrWhiteSpace(request.targetSnapshotId) ? string.Empty : request.targetSnapshotId.Trim();

        lock (PerformanceSyncRoot)
        {
            if (MemorySnapshotOrder.Count < 2 && (string.IsNullOrWhiteSpace(baseId) || string.IsNullOrWhiteSpace(targetId)))
            {
                return SimpleUnityMcpResponse.CreateError(request.requestId, "not_found", "At least two memory snapshots are required to compute diff.");
            }

            if (string.IsNullOrWhiteSpace(targetId))
            {
                targetId = MemorySnapshotOrder[MemorySnapshotOrder.Count - 1];
            }

            if (!MemorySnapshotsById.TryGetValue(targetId, out targetSnapshot))
            {
                return SimpleUnityMcpResponse.CreateError(request.requestId, "not_found", $"Target snapshot not found: {targetId}");
            }

            if (string.IsNullOrWhiteSpace(baseId))
            {
                for (int i = MemorySnapshotOrder.Count - 1; i >= 0; i--)
                {
                    string candidateId = MemorySnapshotOrder[i];
                    if (string.Equals(candidateId, targetId, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    baseId = candidateId;
                    break;
                }
            }

            if (string.IsNullOrWhiteSpace(baseId))
            {
                return SimpleUnityMcpResponse.CreateError(request.requestId, "not_found", "Baseline snapshot could not be resolved.");
            }

            if (!MemorySnapshotsById.TryGetValue(baseId, out baseSnapshot))
            {
                return SimpleUnityMcpResponse.CreateError(request.requestId, "not_found", $"Baseline snapshot not found: {baseId}");
            }

            baseSnapshot = CloneMemorySnapshot(baseSnapshot);
            targetSnapshot = CloneMemorySnapshot(targetSnapshot);
        }

        MemoryDiffData data = new MemoryDiffData
        {
            baseSnapshotId = baseSnapshot.snapshotId,
            targetSnapshotId = targetSnapshot.snapshotId,
            baseSnapshot = baseSnapshot,
            targetSnapshot = targetSnapshot,
            deltaTotalAllocatedMemoryBytes = targetSnapshot.totalAllocatedMemoryBytes - baseSnapshot.totalAllocatedMemoryBytes,
            deltaTotalReservedMemoryBytes = targetSnapshot.totalReservedMemoryBytes - baseSnapshot.totalReservedMemoryBytes,
            deltaTotalUnusedReservedMemoryBytes = targetSnapshot.totalUnusedReservedMemoryBytes - baseSnapshot.totalUnusedReservedMemoryBytes,
            deltaMonoHeapSizeBytes = targetSnapshot.monoHeapSizeBytes - baseSnapshot.monoHeapSizeBytes,
            deltaMonoUsedSizeBytes = targetSnapshot.monoUsedSizeBytes - baseSnapshot.monoUsedSizeBytes,
            deltaGcTotalMemoryBytes = targetSnapshot.gcTotalMemoryBytes - baseSnapshot.gcTotalMemoryBytes,
            deltaGcCollectionCount0 = targetSnapshot.gcCollectionCount0 - baseSnapshot.gcCollectionCount0,
            deltaGcCollectionCount1 = targetSnapshot.gcCollectionCount1 - baseSnapshot.gcCollectionCount1,
            deltaGcCollectionCount2 = targetSnapshot.gcCollectionCount2 - baseSnapshot.gcCollectionCount2
        };

        return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(data));
    }

    private static void OnProfilerCaptureEditorUpdate()
    {
        lock (PerformanceSyncRoot)
        {
            if (activeProfilerCapture == null)
            {
                EditorApplication.update -= OnProfilerCaptureEditorUpdate;
                return;
            }

            TryAppendProfilerSample(activeProfilerCapture);
        }
    }

    private static void OnProfilerDriverNewFrameRecorded(int _, int __)
    {
        try
        {
            latestRecordedProfilerFrameIndex = ProfilerDriver.lastFrameIndex;
        }
        catch
        {
        }
    }

    private static void TryAppendProfilerSample(ProfilerCaptureSessionState capture)
    {
        if (capture == null)
        {
            return;
        }

        ReadMemoryCounters(
            out long gcTotalMemoryBytes,
            out int gcCollectionCount0,
            out int gcCollectionCount1,
            out int gcCollectionCount2,
            out long monoUsedBytes,
            out long totalAllocatedBytes);

        double now = EditorApplication.timeSinceStartup;
        float frameTimeMs = capture.lastSampleEditorTimeSeconds <= 0d
            ? 0f
            : Mathf.Max(0f, (float)((now - capture.lastSampleEditorTimeSeconds) * 1000.0d));

        int gcCollectionsDelta =
            Mathf.Max(0, gcCollectionCount0 - capture.lastGcCollectionCount0) +
            Mathf.Max(0, gcCollectionCount1 - capture.lastGcCollectionCount1) +
            Mathf.Max(0, gcCollectionCount2 - capture.lastGcCollectionCount2);

        ProfilerFrameSampleData sample = new ProfilerFrameSampleData
        {
            sampleIndex = capture.nextSampleIndex++,
            frameIndex = Time.frameCount,
            profilerFrameIndex = TryGetLatestProfilerFrameIndex(out int profilerFrameIndex, out _) ? profilerFrameIndex : -1,
            utc = DateTime.UtcNow.ToString("o"),
            frameTimeMs = frameTimeMs,
            gcTotalMemoryBytes = gcTotalMemoryBytes,
            gcDeltaBytes = gcTotalMemoryBytes - capture.lastGcTotalMemoryBytes,
            gcCollectionsDelta = gcCollectionsDelta,
            monoUsedBytes = monoUsedBytes,
            monoUsedDeltaBytes = monoUsedBytes - capture.lastMonoUsedBytes,
            totalAllocatedBytes = totalAllocatedBytes,
            totalAllocatedDeltaBytes = totalAllocatedBytes - capture.lastTotalAllocatedBytes
        };

        capture.lastSampleEditorTimeSeconds = now;
        capture.lastGcTotalMemoryBytes = gcTotalMemoryBytes;
        capture.lastGcCollectionCount0 = gcCollectionCount0;
        capture.lastGcCollectionCount1 = gcCollectionCount1;
        capture.lastGcCollectionCount2 = gcCollectionCount2;
        capture.lastMonoUsedBytes = monoUsedBytes;
        capture.lastTotalAllocatedBytes = totalAllocatedBytes;

        if (capture.samples.Count >= capture.maxFrames)
        {
            capture.samples.RemoveAt(0);
        }

        capture.samples.Add(sample);
    }

    private static void ReadMemoryCounters(
        out long gcTotalMemoryBytes,
        out int gcCollectionCount0,
        out int gcCollectionCount1,
        out int gcCollectionCount2,
        out long monoUsedBytes,
        out long totalAllocatedBytes)
    {
        gcTotalMemoryBytes = GC.GetTotalMemory(false);
        gcCollectionCount0 = GC.CollectionCount(0);
        gcCollectionCount1 = GC.CollectionCount(1);
        gcCollectionCount2 = GC.CollectionCount(2);
        monoUsedBytes = Profiler.GetMonoUsedSizeLong();
        totalAllocatedBytes = Profiler.GetTotalAllocatedMemoryLong();
    }

    private static bool TryResolveCaptureForRead(string captureId, out ProfilerCaptureSessionState capture, out string error)
    {
        string requestedId = string.IsNullOrWhiteSpace(captureId) ? string.Empty : captureId.Trim();
        capture = activeProfilerCapture ?? lastProfilerCapture;
        if (capture == null)
        {
            error = "No profiler capture found. Start capture first.";
            return false;
        }

        if (!string.IsNullOrWhiteSpace(requestedId) &&
            !string.Equals(capture.captureId, requestedId, StringComparison.OrdinalIgnoreCase))
        {
            error = $"Capture id not found: {requestedId}";
            return false;
        }

        error = string.Empty;
        return true;
    }

    private static MemorySnapshotData BuildMemorySnapshotData(string requestedName)
    {
        ReadMemoryCounters(
            out long gcTotalMemoryBytes,
            out int gcCollectionCount0,
            out int gcCollectionCount1,
            out int gcCollectionCount2,
            out long monoUsedBytes,
            out long totalAllocatedBytes);

        return new MemorySnapshotData
        {
            snapshotId = Guid.NewGuid().ToString("N"),
            name = string.IsNullOrWhiteSpace(requestedName) ? string.Empty : requestedName.Trim(),
            utc = DateTime.UtcNow.ToString("o"),
            totalAllocatedMemoryBytes = totalAllocatedBytes,
            totalReservedMemoryBytes = Profiler.GetTotalReservedMemoryLong(),
            totalUnusedReservedMemoryBytes = Profiler.GetTotalUnusedReservedMemoryLong(),
            monoHeapSizeBytes = Profiler.GetMonoHeapSizeLong(),
            monoUsedSizeBytes = monoUsedBytes,
            gcTotalMemoryBytes = gcTotalMemoryBytes,
            gcCollectionCount0 = gcCollectionCount0,
            gcCollectionCount1 = gcCollectionCount1,
            gcCollectionCount2 = gcCollectionCount2,
            outputPath = string.Empty,
            outputPathAbsolute = string.Empty
        };
    }

    private static void AddMemorySnapshotRecord(MemorySnapshotData snapshot)
    {
        if (snapshot == null || string.IsNullOrWhiteSpace(snapshot.snapshotId))
        {
            return;
        }

        string snapshotId = snapshot.snapshotId.Trim();
        MemorySnapshotsById[snapshotId] = CloneMemorySnapshot(snapshot);
        MemorySnapshotOrder.RemoveAll(id => string.Equals(id, snapshotId, StringComparison.OrdinalIgnoreCase));
        MemorySnapshotOrder.Add(snapshotId);

        while (MemorySnapshotOrder.Count > MaxStoredMemorySnapshots)
        {
            string removeId = MemorySnapshotOrder[0];
            MemorySnapshotOrder.RemoveAt(0);
            MemorySnapshotsById.Remove(removeId);
        }
    }

    private static MemorySnapshotData CloneMemorySnapshot(MemorySnapshotData source)
    {
        if (source == null)
        {
            return null;
        }

        return new MemorySnapshotData
        {
            snapshotId = source.snapshotId ?? string.Empty,
            name = source.name ?? string.Empty,
            utc = source.utc ?? string.Empty,
            totalAllocatedMemoryBytes = source.totalAllocatedMemoryBytes,
            totalReservedMemoryBytes = source.totalReservedMemoryBytes,
            totalUnusedReservedMemoryBytes = source.totalUnusedReservedMemoryBytes,
            monoHeapSizeBytes = source.monoHeapSizeBytes,
            monoUsedSizeBytes = source.monoUsedSizeBytes,
            gcTotalMemoryBytes = source.gcTotalMemoryBytes,
            gcCollectionCount0 = source.gcCollectionCount0,
            gcCollectionCount1 = source.gcCollectionCount1,
            gcCollectionCount2 = source.gcCollectionCount2,
            outputPath = source.outputPath ?? string.Empty,
            outputPathAbsolute = source.outputPathAbsolute ?? string.Empty
        };
    }

    private static ProfilerFrameSampleData CloneProfilerFrameSample(ProfilerFrameSampleData source)
    {
        if (source == null)
        {
            return null;
        }

        return new ProfilerFrameSampleData
        {
            sampleIndex = source.sampleIndex,
            frameIndex = source.frameIndex,
            profilerFrameIndex = source.profilerFrameIndex,
            utc = source.utc ?? string.Empty,
            frameTimeMs = source.frameTimeMs,
            gcTotalMemoryBytes = source.gcTotalMemoryBytes,
            gcDeltaBytes = source.gcDeltaBytes,
            gcCollectionsDelta = source.gcCollectionsDelta,
            monoUsedBytes = source.monoUsedBytes,
            monoUsedDeltaBytes = source.monoUsedDeltaBytes,
            totalAllocatedBytes = source.totalAllocatedBytes,
            totalAllocatedDeltaBytes = source.totalAllocatedDeltaBytes
        };
    }

    private static bool TryGetLatestProfilerFrameIndex(out int frameIndex, out string error)
    {
        frameIndex = -1;
        error = string.Empty;

        if (latestRecordedProfilerFrameIndex >= 0)
        {
            frameIndex = latestRecordedProfilerFrameIndex;
            return true;
        }

        try
        {
            int driverFrameIndex = ProfilerDriver.lastFrameIndex;
            if (driverFrameIndex >= 0)
            {
                frameIndex = driverFrameIndex;
                latestRecordedProfilerFrameIndex = driverFrameIndex;
                return true;
            }
        }
        catch
        {
        }

        if (!TryGetProfilerFrameReflectionCache(out ProfilerFrameReflectionCache cache, out error))
        {
            return false;
        }

        try
        {
            object value = cache.lastFrameIndexMember is PropertyInfo property
                ? property.GetValue(null, null)
                : ((FieldInfo)cache.lastFrameIndexMember).GetValue(null);

            if (value is int resolvedFrameIndex)
            {
                frameIndex = resolvedFrameIndex;
                return true;
            }

            error = "Unity profiler lastFrameIndex returned an unsupported value.";
            return false;
        }
        catch (Exception ex)
        {
            error = $"Failed to read Unity profiler frame index: {ex.Message}";
            return false;
        }
    }

    private static bool TryEnumerateProfilerThreads(int frameIndex, out List<ProfilerThreadSnapshot> threads, out string error)
    {
        threads = new List<ProfilerThreadSnapshot>(8);
        error = string.Empty;

        if (!TryGetProfilerFrameReflectionCache(out ProfilerFrameReflectionCache cache, out error))
        {
            return false;
        }

        int consecutiveMisses = 0;
        for (int threadIndex = 0; threadIndex < 512; threadIndex++)
        {
            if (!TryOpenProfilerThread(cache, frameIndex, threadIndex, out ProfilerThreadSnapshot thread, out string openError))
            {
                if (thread != null)
                {
                    thread.Dispose();
                }

                if (threadIndex > 31 && threads.Count == 0)
                {
                    error = openError;
                    return false;
                }

                consecutiveMisses++;
                if (threads.Count > 0 && consecutiveMisses >= 8)
                {
                    break;
                }

                continue;
            }

            consecutiveMisses = 0;
            threads.Add(thread);
        }

        if (threads.Count == 0)
        {
            error = $"Unity profiler returned no valid threads for frame {frameIndex}.";
            return false;
        }

        return true;
    }

    private static bool TryOpenProfilerThread(ProfilerFrameReflectionCache cache, int frameIndex, int threadIndex, out ProfilerThreadSnapshot thread, out string error)
    {
        thread = null;
        error = string.Empty;

        if (cache == null)
        {
            error = "Profiler reflection cache is not initialized.";
            return false;
        }

        object rawView = null;
        try
        {
            rawView = cache.getRawFrameDataViewMethod.Invoke(null, new object[] { frameIndex, threadIndex });
            if (rawView == null)
            {
                error = $"Profiler raw frame view is unavailable for frame {frameIndex}, thread {threadIndex}.";
                return false;
            }

            if (!ReadProfilerBool(cache.rawValidMember, rawView))
            {
                error = $"Profiler raw frame view is invalid for frame {frameIndex}, thread {threadIndex}.";
                DisposeReflectedProfilerView(cache.disposeMethod, rawView);
                return false;
            }

            thread = new ProfilerThreadSnapshot
            {
                rawView = rawView,
                frameIndex = ReadProfilerInt(cache.rawFrameIndexMember, rawView, frameIndex),
                threadIndex = ReadProfilerInt(cache.rawThreadIndexMember, rawView, threadIndex),
                threadId = ReadProfilerLong(cache.rawThreadIdMember, rawView, 0L),
                threadName = ReadProfilerString(cache.rawThreadNameMember, rawView),
                threadGroupName = ReadProfilerString(cache.rawThreadGroupNameMember, rawView),
                sampleCount = ReadProfilerInt(cache.rawSampleCountMember, rawView, 0),
                disposeMethod = cache.disposeMethod,
                getSampleChildrenCountMethod = cache.getSampleChildrenCountMethod,
                getSampleNameMethod = cache.getSampleNameMethod,
                getSampleStartTimeMsMethod = cache.getSampleStartTimeMsMethod,
                getSampleTimeMsMethod = cache.getSampleTimeMsMethod
            };

            return true;
        }
        catch (Exception ex)
        {
            DisposeReflectedProfilerView(cache.disposeMethod, rawView);
            error = $"Failed to open profiler raw frame data for frame {frameIndex}, thread {threadIndex}: {ex.Message}";
            return false;
        }
    }

    private static void BuildProfilerSampleNodeTree(
        ProfilerThreadSnapshot thread,
        int sampleIndex,
        int depth,
        int maxDepth,
        ref int remainingNodes,
        ref bool truncated,
        out ProfilerFrameNodeData node)
    {
        node = null;
        if (thread == null || sampleIndex < 0 || sampleIndex >= thread.sampleCount)
        {
            truncated = true;
            return;
        }

        if (remainingNodes <= 0)
        {
            truncated = true;
            return;
        }

        int childrenCount = thread.GetSampleChildrenCount(sampleIndex);
        node = new ProfilerFrameNodeData
        {
            sampleIndex = sampleIndex,
            name = thread.GetSampleName(sampleIndex),
            startTimeMs = thread.GetSampleStartTimeMs(sampleIndex),
            durationMs = thread.GetSampleTimeMs(sampleIndex),
            childrenCount = childrenCount,
            childrenTruncated = false,
            children = Array.Empty<ProfilerFrameNodeData>()
        };

        remainingNodes--;
        if (remainingNodes <= 0 && childrenCount > 0)
        {
            truncated = true;
            node.childrenTruncated = true;
            return;
        }

        if (childrenCount <= 0)
        {
            return;
        }

        if (depth >= maxDepth - 1)
        {
            node.childrenTruncated = true;
            truncated = true;
            return;
        }

        List<ProfilerFrameNodeData> children = new List<ProfilerFrameNodeData>(Mathf.Min(childrenCount, 16));
        int nextSampleIndex = sampleIndex + 1;
        for (int i = 0; i < childrenCount; i++)
        {
            if (nextSampleIndex >= thread.sampleCount)
            {
                truncated = true;
                node.childrenTruncated = true;
                break;
            }

            if (remainingNodes <= 0)
            {
                truncated = true;
                node.childrenTruncated = true;
                break;
            }

            BuildProfilerSampleNodeTree(thread, nextSampleIndex, depth + 1, maxDepth, ref remainingNodes, ref truncated, out ProfilerFrameNodeData childNode);
            if (childNode != null)
            {
                children.Add(childNode);
            }

            nextSampleIndex = SkipProfilerSampleSubtree(thread, nextSampleIndex, ref truncated);
        }

        if (children.Count > 0)
        {
            node.children = children.ToArray();
        }
    }

    private static int SkipProfilerSampleSubtree(ProfilerThreadSnapshot thread, int sampleIndex, ref bool truncated)
    {
        if (thread == null || sampleIndex < 0 || sampleIndex >= thread.sampleCount)
        {
            truncated = true;
            return Mathf.Max(sampleIndex + 1, 0);
        }

        int nextSampleIndex = sampleIndex + 1;
        int childrenCount = thread.GetSampleChildrenCount(sampleIndex);
        for (int i = 0; i < childrenCount; i++)
        {
            nextSampleIndex = SkipProfilerSampleSubtree(thread, nextSampleIndex, ref truncated);
            if (nextSampleIndex > thread.sampleCount)
            {
                truncated = true;
                return thread.sampleCount;
            }
        }

        return nextSampleIndex;
    }

    private static int ResolveProfilerThreadSelection(List<ProfilerThreadSnapshot> threads, int requestedThreadIndex)
    {
        if (threads == null || threads.Count == 0)
        {
            return -1;
        }

        if (requestedThreadIndex >= 0)
        {
            for (int i = 0; i < threads.Count; i++)
            {
                if (threads[i] != null && threads[i].threadIndex == requestedThreadIndex)
                {
                    return i;
                }
            }

            return -1;
        }

        for (int i = 0; i < threads.Count; i++)
        {
            if (!string.IsNullOrWhiteSpace(threads[i].threadName) &&
                threads[i].threadName.IndexOf("main", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return i;
            }
        }

        return 0;
    }

    private static void DisposeProfilerThreads(List<ProfilerThreadSnapshot> threads)
    {
        if (threads == null)
        {
            return;
        }

        for (int i = 0; i < threads.Count; i++)
        {
            threads[i]?.Dispose();
        }
    }

    private static bool TryGetProfilerFrameReflectionCache(out ProfilerFrameReflectionCache cache, out string error)
    {
        if (profilerFrameReflectionCache != null)
        {
            cache = profilerFrameReflectionCache;
            error = string.Empty;
            return true;
        }

        Type profilerDriverType = FindLoadedType("UnityEditorInternal.ProfilerDriver");
        Type rawFrameDataViewType = FindLoadedType("UnityEditor.Profiling.RawFrameDataView")
            ?? FindLoadedType("UnityEditorInternal.RawFrameDataView");
        if (profilerDriverType == null || rawFrameDataViewType == null)
        {
            cache = null;
            error = "Unity editor profiler frame APIs are unavailable in this editor version.";
            return false;
        }

        MethodInfo getRawFrameDataViewMethod = profilerDriverType.GetMethod(
            "GetRawFrameDataView",
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static,
            null,
            new[] { typeof(int), typeof(int) },
            null);

        MemberInfo lastFrameIndexMember = (MemberInfo)profilerDriverType.GetProperty("lastFrameIndex", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
            ?? profilerDriverType.GetField("lastFrameIndex", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        MemberInfo rawValidMember = (MemberInfo)rawFrameDataViewType.GetProperty("valid", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            ?? rawFrameDataViewType.GetField("valid", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        MemberInfo rawFrameIndexMember = (MemberInfo)rawFrameDataViewType.GetProperty("frameIndex", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            ?? rawFrameDataViewType.GetField("frameIndex", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        MemberInfo rawThreadIndexMember = (MemberInfo)rawFrameDataViewType.GetProperty("threadIndex", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            ?? rawFrameDataViewType.GetField("threadIndex", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        MemberInfo rawThreadIdMember = (MemberInfo)rawFrameDataViewType.GetProperty("threadId", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            ?? rawFrameDataViewType.GetField("threadId", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        MemberInfo rawThreadNameMember = (MemberInfo)rawFrameDataViewType.GetProperty("threadName", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            ?? rawFrameDataViewType.GetField("threadName", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        MemberInfo rawThreadGroupNameMember = (MemberInfo)rawFrameDataViewType.GetProperty("threadGroupName", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            ?? rawFrameDataViewType.GetField("threadGroupName", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        MemberInfo rawSampleCountMember = (MemberInfo)rawFrameDataViewType.GetProperty("sampleCount", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            ?? rawFrameDataViewType.GetField("sampleCount", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        MethodInfo getSampleChildrenCountMethod = rawFrameDataViewType.GetMethod("GetSampleChildrenCount", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, new[] { typeof(int) }, null);
        MethodInfo getSampleNameMethod = rawFrameDataViewType.GetMethod("GetSampleName", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, new[] { typeof(int) }, null);
        MethodInfo getSampleStartTimeMsMethod = rawFrameDataViewType.GetMethod("GetSampleStartTimeMs", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, new[] { typeof(int) }, null);
        MethodInfo getSampleTimeMsMethod = rawFrameDataViewType.GetMethod("GetSampleTimeMs", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, new[] { typeof(int) }, null);
        MethodInfo disposeMethod = rawFrameDataViewType.GetMethod("Dispose", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);

        if (getRawFrameDataViewMethod == null ||
            lastFrameIndexMember == null ||
            rawValidMember == null ||
            rawFrameIndexMember == null ||
            rawThreadIndexMember == null ||
            rawThreadNameMember == null ||
            rawSampleCountMember == null ||
            getSampleChildrenCountMethod == null ||
            getSampleNameMethod == null ||
            getSampleStartTimeMsMethod == null ||
            getSampleTimeMsMethod == null ||
            disposeMethod == null)
        {
            cache = null;
            error = "Unity editor profiler frame API shape did not match expected members.";
            return false;
        }

        cache = new ProfilerFrameReflectionCache
        {
            getRawFrameDataViewMethod = getRawFrameDataViewMethod,
            lastFrameIndexMember = lastFrameIndexMember,
            rawValidMember = rawValidMember,
            rawFrameIndexMember = rawFrameIndexMember,
            rawThreadIndexMember = rawThreadIndexMember,
            rawThreadIdMember = rawThreadIdMember,
            rawThreadNameMember = rawThreadNameMember,
            rawThreadGroupNameMember = rawThreadGroupNameMember,
            rawSampleCountMember = rawSampleCountMember,
            getSampleChildrenCountMethod = getSampleChildrenCountMethod,
            getSampleNameMethod = getSampleNameMethod,
            getSampleStartTimeMsMethod = getSampleStartTimeMsMethod,
            getSampleTimeMsMethod = getSampleTimeMsMethod,
            disposeMethod = disposeMethod
        };

        profilerFrameReflectionCache = cache;
        error = string.Empty;
        return true;
    }

    private static Type FindLoadedType(string fullName)
    {
        if (string.IsNullOrWhiteSpace(fullName))
        {
            return null;
        }

        Type exactType = Type.GetType(fullName, false);
        if (exactType != null)
        {
            return exactType;
        }

        Type unityEditorType = Type.GetType($"{fullName}, UnityEditor", false);
        if (unityEditorType != null)
        {
            return unityEditorType;
        }

        Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
        for (int i = 0; i < assemblies.Length; i++)
        {
            Type loadedType = assemblies[i]?.GetType(fullName, false);
            if (loadedType != null)
            {
                return loadedType;
            }
        }

        return null;
    }

    private static int ReadProfilerInt(MemberInfo member, object target, int fallback)
    {
        object value = ReadProfilerMemberValue(member, target);
        return value is int intValue ? intValue : fallback;
    }

    private static long ReadProfilerLong(MemberInfo member, object target, long fallback)
    {
        object value = ReadProfilerMemberValue(member, target);
        if (value is long longValue)
        {
            return longValue;
        }

        if (value is ulong ulongValue)
        {
            return unchecked((long)ulongValue);
        }

        if (value is int intValue)
        {
            return intValue;
        }

        return fallback;
    }

    private static bool ReadProfilerBool(MemberInfo member, object target)
    {
        object value = ReadProfilerMemberValue(member, target);
        return value is bool boolValue && boolValue;
    }

    private static string ReadProfilerString(MemberInfo member, object target)
    {
        object value = ReadProfilerMemberValue(member, target);
        return value as string ?? string.Empty;
    }

    private static object ReadProfilerMemberValue(MemberInfo member, object target)
    {
        if (member is PropertyInfo property)
        {
            return property.GetValue(target, null);
        }

        if (member is FieldInfo field)
        {
            return field.GetValue(target);
        }

        return null;
    }

    private static void DisposeReflectedProfilerView(MethodInfo disposeMethod, object rawView)
    {
        if (disposeMethod == null || rawView == null)
        {
            return;
        }

        try
        {
            disposeMethod.Invoke(rawView, null);
        }
        catch
        {
        }
    }

    private sealed class ProfilerFrameReflectionCache
    {
        public MethodInfo getRawFrameDataViewMethod;
        public MemberInfo lastFrameIndexMember;
        public MemberInfo rawValidMember;
        public MemberInfo rawFrameIndexMember;
        public MemberInfo rawThreadIndexMember;
        public MemberInfo rawThreadIdMember;
        public MemberInfo rawThreadNameMember;
        public MemberInfo rawThreadGroupNameMember;
        public MemberInfo rawSampleCountMember;
        public MethodInfo getSampleChildrenCountMethod;
        public MethodInfo getSampleNameMethod;
        public MethodInfo getSampleStartTimeMsMethod;
        public MethodInfo getSampleTimeMsMethod;
        public MethodInfo disposeMethod;
    }

    private sealed class ProfilerThreadSnapshot : IDisposable
    {
        public object rawView;
        public int frameIndex;
        public int threadIndex;
        public long threadId;
        public string threadName;
        public string threadGroupName;
        public int sampleCount;
        public MethodInfo disposeMethod;
        public MethodInfo getSampleChildrenCountMethod;
        public MethodInfo getSampleNameMethod;
        public MethodInfo getSampleStartTimeMsMethod;
        public MethodInfo getSampleTimeMsMethod;

        public int GetSampleChildrenCount(int sampleIndex)
        {
            object value = getSampleChildrenCountMethod.Invoke(rawView, new object[] { sampleIndex });
            return value is int intValue ? intValue : 0;
        }

        public string GetSampleName(int sampleIndex)
        {
            object value = getSampleNameMethod.Invoke(rawView, new object[] { sampleIndex });
            return value as string ?? string.Empty;
        }

        public float GetSampleStartTimeMs(int sampleIndex)
        {
            object value = getSampleStartTimeMsMethod.Invoke(rawView, new object[] { sampleIndex });
            if (value is double doubleValue)
            {
                return (float)doubleValue;
            }

            if (value is float floatValue)
            {
                return floatValue;
            }

            return 0f;
        }

        public float GetSampleTimeMs(int sampleIndex)
        {
            object value = getSampleTimeMsMethod.Invoke(rawView, new object[] { sampleIndex });
            return value is float floatValue ? floatValue : 0f;
        }

        public void Dispose()
        {
            DisposeReflectedProfilerView(disposeMethod, rawView);
            rawView = null;
        }
    }

    private static bool TryResolveMemorySnapshotOutputPath(string requestedPath, out string relativePath, out string absolutePath, out string error)
    {
        relativePath = string.Empty;
        absolutePath = string.Empty;
        error = string.Empty;

        string projectRoot = Path.GetFullPath(Directory.GetCurrentDirectory());
        string candidate = requestedPath.Trim();
        if (candidate.EndsWith("/") || candidate.EndsWith("\\"))
        {
            candidate = Path.Combine(candidate, BuildTimestampedMemoryFileName());
        }

        string fullPath = Path.IsPathRooted(candidate)
            ? Path.GetFullPath(candidate)
            : Path.GetFullPath(Path.Combine(projectRoot, candidate));
        if (!fullPath.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            fullPath += ".json";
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

    private static string BuildTimestampedMemoryFileName()
    {
        return $"memory_{DateTime.UtcNow:yyyyMMdd_HHmmssfff}.json";
    }

    private static SimpleUnityMcpResponse HandleGetGameObjectFull(SimpleUnityMcpRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.targetPath))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "targetPath is required.");
        }

        GameObject target = ResolveGameObjectByPath(request.targetPath.Trim(), request.includeInactive);
        if (target == null)
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "not_found", $"GameObject not found: {request.targetPath}");
        }

        GameObjectFullData data = new GameObjectFullData
        {
            summary = BuildGameObjectInfoData(target),
            componentSnapshots = BuildComponentSnapshots(target)
        };

        return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(data));
    }

    private static SimpleUnityMcpResponse HandleFindAssetReferences(SimpleUnityMcpRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.assetPath))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "assetPath is required.");
        }

        string assetPath = NormalizeAssetPath(request.assetPath.Trim());
        string mode = string.IsNullOrWhiteSpace(request.mode) ? "both" : request.mode.Trim().ToLowerInvariant();
        if (mode != "both" && mode != "dependencies" && mode != "referencers")
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", $"Invalid mode '{request.mode}'. Allowed: both, dependencies, referencers.");
        }

        bool recursive = request.recursive;

        bool includePackages = request.includePackages;
        int maxCount = Mathf.Clamp(
            request.maxCount > 0 ? request.maxCount : (request.pageSize > 0 ? request.pageSize : 1000),
            1,
            5000);

        string[] allAssetPaths = AssetDatabase.GetAllAssetPaths();
        if (!AssetPathExists(allAssetPaths, assetPath))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "not_found", $"Asset path not found: {assetPath}");
        }

        bool includeDependencies = mode == "both" || mode == "dependencies";
        bool includeReferencers = mode == "both" || mode == "referencers";
        const int MaxReferencerScanCandidates = 3000;
        const long MaxReferencerScanMs = 4000;
        bool referencerScanBudgetExceeded = false;

        List<string> dependencyList = new List<string>();
        if (includeDependencies)
        {
            string[] dependencies = AssetDatabase.GetDependencies(assetPath, recursive);
            for (int i = 0; i < dependencies.Length; i++)
            {
                string dependency = NormalizeAssetPath(dependencies[i]);
                if (string.Equals(dependency, assetPath, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!includePackages && !dependency.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!dependencyList.Contains(dependency))
                {
                    dependencyList.Add(dependency);
                }
            }

            dependencyList.Sort(StringComparer.OrdinalIgnoreCase);
        }

        List<string> referencerList = new List<string>();
        if (includeReferencers)
        {
            string targetDirectory = NormalizeAssetPath(Path.GetDirectoryName(assetPath) ?? string.Empty).TrimEnd('/');
            Array.Sort(allAssetPaths, (left, right) => CompareReferencerScanPriority(left, right, targetDirectory));
            Stopwatch stopwatch = Stopwatch.StartNew();
            int scannedCandidates = 0;
            for (int i = 0; i < allAssetPaths.Length; i++)
            {
                if (scannedCandidates >= MaxReferencerScanCandidates)
                {
                    referencerScanBudgetExceeded = true;
                    break;
                }

                if ((scannedCandidates % 64) == 0 && stopwatch.ElapsedMilliseconds > MaxReferencerScanMs)
                {
                    referencerScanBudgetExceeded = true;
                    break;
                }

                string candidate = NormalizeAssetPath(allAssetPaths[i]);
                if (string.IsNullOrWhiteSpace(candidate))
                {
                    continue;
                }

                if (string.Equals(candidate, assetPath, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!candidate.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase) &&
                    !candidate.StartsWith("Packages/", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!includePackages && !candidate.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (AssetDatabase.IsValidFolder(candidate))
                {
                    continue;
                }

                scannedCandidates++;
                string[] candidateDependencies = AssetDatabase.GetDependencies(candidate, recursive);
                bool referencesAsset = false;
                for (int depIndex = 0; depIndex < candidateDependencies.Length; depIndex++)
                {
                    if (string.Equals(NormalizeAssetPath(candidateDependencies[depIndex]), assetPath, StringComparison.OrdinalIgnoreCase))
                    {
                        referencesAsset = true;
                        break;
                    }
                }

                if (referencesAsset)
                {
                    referencerList.Add(candidate);
                }
            }

            referencerList.Sort(StringComparer.OrdinalIgnoreCase);
        }

        int totalDependencies = dependencyList.Count;
        int totalReferencers = referencerList.Count;
        bool dependenciesTruncated = totalDependencies > maxCount;
        bool referencersTruncated = totalReferencers > maxCount || referencerScanBudgetExceeded;

        AssetReferencesData data = new AssetReferencesData
        {
            assetPath = assetPath,
            mode = mode,
            recursive = recursive,
            includePackages = includePackages,
            maxCount = maxCount,
            totalDependencies = totalDependencies,
            totalReferencers = totalReferencers,
            dependenciesTruncated = dependenciesTruncated,
            referencersTruncated = referencersTruncated,
            dependencies = dependencyList.GetRange(0, Mathf.Min(maxCount, dependencyList.Count)).ToArray(),
            referencers = referencerList.GetRange(0, Mathf.Min(maxCount, referencerList.Count)).ToArray()
        };

        return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(data));
    }

    private static int CompareReferencerScanPriority(string left, string right, string targetDirectory)
    {
        int leftPriority = GetReferencerScanPriority(left, targetDirectory);
        int rightPriority = GetReferencerScanPriority(right, targetDirectory);
        int priorityComparison = leftPriority.CompareTo(rightPriority);
        return priorityComparison != 0
            ? priorityComparison
            : StringComparer.OrdinalIgnoreCase.Compare(left, right);
    }

    private static int GetReferencerScanPriority(string candidate, string targetDirectory)
    {
        string normalized = NormalizeAssetPath(candidate);
        string candidateDirectory = NormalizeAssetPath(Path.GetDirectoryName(normalized) ?? string.Empty).TrimEnd('/');
        if (!string.IsNullOrEmpty(targetDirectory) &&
            string.Equals(candidateDirectory, targetDirectory, StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        return normalized.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase) ? 1 : 2;
    }

    private static bool AssetPathExists(string[] allAssetPaths, string assetPath)
    {
        if (allAssetPaths == null || string.IsNullOrWhiteSpace(assetPath))
        {
            return false;
        }

        for (int i = 0; i < allAssetPaths.Length; i++)
        {
            if (string.Equals(NormalizeAssetPath(allAssetPaths[i]), assetPath, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static ComponentSnapshotData[] BuildComponentSnapshots(GameObject target)
    {
        Component[] components = target.GetComponents<Component>();
        List<ComponentSnapshotData> snapshots = new List<ComponentSnapshotData>(components.Length);

        for (int i = 0; i < components.Length; i++)
        {
            Component component = components[i];
            if (component == null)
            {
                snapshots.Add(new ComponentSnapshotData
                {
                    componentType = "MissingScript",
                    missingScript = true,
                    propertyCount = 0,
                    properties = new SerializedPropertySnapshotData[0]
                });
                continue;
            }

            SerializedPropertySnapshotData[] properties = BuildSerializedProperties(component);
            snapshots.Add(new ComponentSnapshotData
            {
                componentType = component.GetType().Name,
                missingScript = false,
                propertyCount = properties.Length,
                properties = properties
            });
        }

        return snapshots.ToArray();
    }

    private static SerializedPropertySnapshotData[] BuildSerializedProperties(Component component)
    {
        SerializedObject serializedObject;
        try
        {
            serializedObject = new SerializedObject(component);
        }
        catch
        {
            return new SerializedPropertySnapshotData[0];
        }

        List<SerializedPropertySnapshotData> properties = new List<SerializedPropertySnapshotData>(64);
        SerializedProperty iterator = serializedObject.GetIterator();
        bool enterChildren = true;
        while (iterator.NextVisible(enterChildren))
        {
            properties.Add(new SerializedPropertySnapshotData
            {
                path = iterator.propertyPath,
                displayName = iterator.displayName,
                type = iterator.propertyType.ToString(),
                depth = iterator.depth,
                isArray = iterator.isArray,
                value = SerializedPropertyToString(iterator)
            });

            enterChildren = false;
        }

        return properties.ToArray();
    }

    private static string SerializedPropertyToString(SerializedProperty property)
    {
        switch (property.propertyType)
        {
            case SerializedPropertyType.Integer:
                return property.intValue.ToString(CultureInfo.InvariantCulture);
            case SerializedPropertyType.Boolean:
                return property.boolValue ? "true" : "false";
            case SerializedPropertyType.Float:
                return property.floatValue.ToString("R", CultureInfo.InvariantCulture);
            case SerializedPropertyType.String:
                return property.stringValue ?? string.Empty;
            case SerializedPropertyType.Color:
                Color color = property.colorValue;
                return $"{color.r.ToString("R", CultureInfo.InvariantCulture)},{color.g.ToString("R", CultureInfo.InvariantCulture)},{color.b.ToString("R", CultureInfo.InvariantCulture)},{color.a.ToString("R", CultureInfo.InvariantCulture)}";
            case SerializedPropertyType.ObjectReference:
                UnityEngine.Object referencedObject = property.objectReferenceValue;
                if (referencedObject == null)
                {
                    return "null";
                }

                string assetPath = AssetDatabase.GetAssetPath(referencedObject);
                return string.IsNullOrWhiteSpace(assetPath)
                    ? referencedObject.name
                    : NormalizeAssetPath(assetPath);
            case SerializedPropertyType.LayerMask:
                return property.intValue.ToString(CultureInfo.InvariantCulture);
            case SerializedPropertyType.Enum:
                return property.enumDisplayNames != null &&
                    property.enumValueIndex >= 0 &&
                    property.enumValueIndex < property.enumDisplayNames.Length
                    ? property.enumDisplayNames[property.enumValueIndex]
                    : property.enumValueIndex.ToString(CultureInfo.InvariantCulture);
            case SerializedPropertyType.Vector2:
                Vector2 vector2 = property.vector2Value;
                return $"{vector2.x.ToString("R", CultureInfo.InvariantCulture)},{vector2.y.ToString("R", CultureInfo.InvariantCulture)}";
            case SerializedPropertyType.Vector3:
                Vector3 vector3 = property.vector3Value;
                return $"{vector3.x.ToString("R", CultureInfo.InvariantCulture)},{vector3.y.ToString("R", CultureInfo.InvariantCulture)},{vector3.z.ToString("R", CultureInfo.InvariantCulture)}";
            case SerializedPropertyType.Vector4:
                Vector4 vector4 = property.vector4Value;
                return $"{vector4.x.ToString("R", CultureInfo.InvariantCulture)},{vector4.y.ToString("R", CultureInfo.InvariantCulture)},{vector4.z.ToString("R", CultureInfo.InvariantCulture)},{vector4.w.ToString("R", CultureInfo.InvariantCulture)}";
            case SerializedPropertyType.Rect:
                Rect rect = property.rectValue;
                return $"{rect.x.ToString("R", CultureInfo.InvariantCulture)},{rect.y.ToString("R", CultureInfo.InvariantCulture)},{rect.width.ToString("R", CultureInfo.InvariantCulture)},{rect.height.ToString("R", CultureInfo.InvariantCulture)}";
            case SerializedPropertyType.Bounds:
                Bounds bounds = property.boundsValue;
                Vector3 center = bounds.center;
                Vector3 size = bounds.size;
                return $"center:{center.x.ToString("R", CultureInfo.InvariantCulture)},{center.y.ToString("R", CultureInfo.InvariantCulture)},{center.z.ToString("R", CultureInfo.InvariantCulture)};size:{size.x.ToString("R", CultureInfo.InvariantCulture)},{size.y.ToString("R", CultureInfo.InvariantCulture)},{size.z.ToString("R", CultureInfo.InvariantCulture)}";
            case SerializedPropertyType.Quaternion:
                Quaternion quaternion = property.quaternionValue;
                return $"{quaternion.x.ToString("R", CultureInfo.InvariantCulture)},{quaternion.y.ToString("R", CultureInfo.InvariantCulture)},{quaternion.z.ToString("R", CultureInfo.InvariantCulture)},{quaternion.w.ToString("R", CultureInfo.InvariantCulture)}";
            default:
                if (property.isArray && property.propertyType != SerializedPropertyType.String)
                {
                    return $"Array(size={property.arraySize.ToString(CultureInfo.InvariantCulture)})";
                }

                return string.Empty;
        }
    }
}
