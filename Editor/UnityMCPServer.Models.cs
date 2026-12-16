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
    [Serializable]
    public sealed class UnityMcpStatusSnapshot
    {
        public bool isRunning;
        public string endpoint;
        public int configuredPort;
        public bool autoStart;
        public bool isMainEditorInstance;
        public bool authTokenConfigured;
        public bool journalEnabled;
        public string journalFilePath;
        public long journalFileSizeBytes;
        public int journalMaxBytes;
        public bool journalRotateDaily;
        public string mutationPolicy;
        public string[] confirmWriteAllowlist;
        public string activeTestJobId;
    }

    private class SimpleUnityMcpRequest
    {
        public string command;
        public string requestId;
        public string authToken;
        public string idempotencyKey;
        public bool confirmWrite;
        public bool dryRun;
        public bool compile;
        public bool waitForReady;
        public int timeoutMs;
        public string mode;
        public string playModeConfig;
        public bool includePerformanceTests;
        public string sequenceId;
        public string inputSequence;
        public int repeatCount;
        public string jobId;
        public string testFilter;
        public string testNames;
        public string groupNames;
        public string categoryNames;
        public string assemblyNames;
        public int count;
        public string logTypes;
        public bool includeStacktrace;
        public string filterText;
        public string scenePath;
        public string prefabPath;
        public string parentPath;
        public string name;
        public string primitiveType;
        public bool includeInactive;
        public int maxCount;
        public string searchTerm;
        public string searchMethod;
        public string targetPath;
        public string pathsCsv;
        public bool worldSpace;
        public string position;
        public string rotation;
        public string scale;
        public string action;
        public string componentType;
        public string propertyName;
        public string value;
        public string layer;
        public string tagName;
        public string outputPath;
        public int superSize;
        public string buildTarget;
        public string buildScenes;
        public bool developmentBuild;
        public bool allowDebugging;
        public bool cleanBuild;
        public string assetPath;
        public string content;
        public bool overwrite;
        public string shaderName;
        public string joinCode;
        public bool recursive;
        public bool includePackages;
        public bool includeDependencies;
        public int cursor;
        public int pageSize;
        public string captureId;
        public int sampleIndex = -1;
        public int frameIndex = -1;
        public int threadIndex = -1;
        public int depth;
        public string baseSnapshotId;
        public string targetSnapshotId;
    }

    [Serializable]
    private class SimpleUnityMcpResponse
    {
        public bool success;
        public string requestId;
        public string error;
        public string errorCode;
        public string dataJson;
        public string serverVersion;

        public static SimpleUnityMcpResponse CreateSuccess(string requestIdValue, string dataJsonValue)
        {
            return new SimpleUnityMcpResponse
            {
                success = true,
                requestId = requestIdValue,
                error = string.Empty,
                errorCode = string.Empty,
                dataJson = dataJsonValue ?? string.Empty,
                serverVersion = ServerVersion
            };
        }

        public static SimpleUnityMcpResponse CreateError(string requestIdValue, string message)
        {
            return CreateError(requestIdValue, "internal_error", message);
        }

        public static SimpleUnityMcpResponse CreateError(string requestIdValue, string errorCodeValue, string message)
        {
            return new SimpleUnityMcpResponse
            {
                success = false,
                requestId = requestIdValue,
                error = message ?? "Unknown error.",
                errorCode = string.IsNullOrWhiteSpace(errorCodeValue) ? "internal_error" : errorCodeValue,
                dataJson = string.Empty,
                serverVersion = ServerVersion
            };
        }

        public SimpleUnityMcpResponse CloneForRequest(string requestIdValue)
        {
            return new SimpleUnityMcpResponse
            {
                success = success,
                requestId = requestIdValue,
                error = error,
                errorCode = errorCode,
                dataJson = dataJson,
                serverVersion = serverVersion
            };
        }
    }

    [Serializable]
    private class PingData
    {
        public string message;
        public string utc;
        public string version;
    }

    [Serializable]
    private class EditorStateData
    {
        public bool isPlaying;
        public bool isCompiling;
        public bool isUpdating;
        public bool scriptCompilationFailed;
        public string activeSceneName;
        public string activeScenePath;
        public int selectionCount;
    }

    [Serializable]
    private class RefreshData
    {
        public bool refreshTriggered;
        public bool compileRequested;
        public bool waitForReadyRequested;
        public bool isCompiling;
        public bool isUpdating;
    }

    [Serializable]
    private class ConsoleEntriesData
    {
        public int returnedCount;
        public ConsoleEntryData[] entries;
    }

    [Serializable]
    private class ConsoleEntryData
    {
        public string type;
        public string message;
        public string file;
        public int line;
        public string stackTrace;
    }

    [Serializable]
    private class ClearConsoleData
    {
        public bool cleared;
    }

    [Serializable]
    private class RunTestsData
    {
        public string jobId;
        public string status;
        public string mode;
        public bool filtered;
        public string filterSummary;
    }

    [Serializable]
    private class BuildPlayerData
    {
        public string buildId;
        public string status;
        public string utc;
        public string result;
        public string message;
        public string target;
        public string outputPath;
        public string outputPathAbsolute;
        public bool developmentBuild;
        public bool allowDebugging;
        public bool cleanBuild;
        public int sceneCount;
        public string[] scenes;
        public float durationSeconds;
        public long totalSizeBytes;
        public int totalErrors;
        public int totalWarnings;
    }

    [Serializable]
    private class BuildStatusData
    {
        public bool isBuildingPlayer;
        public bool hasActiveBuild;
        public string activeBuildId;
        public bool hasLastBuild;
        public BuildPlayerData lastBuild;
    }

    [Serializable]
    private class OpenTestResultsData
    {
        public bool opened;
        public bool exists;
        public bool dryRun;
        public string resolvedPath;
        public string resolvedPathAbsolute;
        public string note;
    }

    [Serializable]
    private class SceneLoadData
    {
        public bool loaded;
        public string sceneName;
        public string scenePath;
    }

    [Serializable]
    private class SceneSaveData
    {
        public bool saved;
        public string sceneName;
        public string scenePath;
    }

    [Serializable]
    private class SceneCreateData
    {
        public bool created;
        public string sceneName;
        public string scenePath;
    }

    [Serializable]
    private class SceneGetData
    {
        public string sceneName;
        public string scenePath;
        public bool isLoaded;
        public bool isDirty;
        public int rootObjectCount;
        public string[] rootObjectPaths;
    }

    [Serializable]
    private class OpenedSceneEntryData
    {
        public string sceneName;
        public string scenePath;
        public bool isLoaded;
        public bool isDirty;
        public bool isActive;
    }

    [Serializable]
    private class SceneListOpenedData
    {
        public int openedSceneCount;
        public string activeSceneName;
        public string activeScenePath;
        public OpenedSceneEntryData[] scenes;
    }

    [Serializable]
    private class SceneSetActiveData
    {
        public bool setActive;
        public string sceneName;
        public string scenePath;
        public int openedSceneCount;
    }

    [Serializable]
    private class SceneUnloadData
    {
        public bool unloaded;
        public string sceneName;
        public string scenePath;
        public int openedSceneCount;
    }

    [Serializable]
    private class PlayStateData
    {
        public bool isPlaying;
        public bool isPaused;
        public bool isCompiling;
        public bool isUpdating;
        public bool willChangePlaymode;
    }

    [Serializable]
    private class PlayActionData
    {
        public string action;
        public bool requested;
        public bool isPlaying;
        public bool isPaused;
        public bool willChangePlaymode;
        public bool usedPlayModeFramework;
        public string playModeConfigPath;
        public string playModeConfigName;
    }

    [Serializable]
    private class PlayStepData
    {
        public bool stepped;
        public bool isPlaying;
        public bool isPaused;
        public bool willChangePlaymode;
    }

    [Serializable]
    private class DevToolsToggleData
    {
        public string action;
        public bool requested;
        public bool success;
        public bool isPlaying;
        public bool mouseOverrideActive;
        public bool panelVisible;
        public string note;
    }

    [Serializable]
    private class InputSequenceStartData
    {
        public string sequenceId;
        public string status;
        public int totalSteps;
        public int repeatCount;
        public string note;
    }

    [Serializable]
    private class InputSequenceStatusData
    {
        public string sequenceId;
        public string status;
        public int totalSteps;
        public int executedSteps;
        public int currentStepIndex;
        public int repeatsCompleted;
        public int repeatCount;
        public string error;
        public string note;
    }

    [Serializable]
    private class SceneHierarchyData
    {
        public string sceneName;
        public string scenePath;
        public int cursor;
        public int pageSize;
        public string nextCursor;
        public int returnedCount;
        public int totalScanned;
        public bool truncated;
        public HierarchyEntryData[] entries;
    }

    [Serializable]
    private class PrefabHierarchyData
    {
        public string prefabPath;
        public int cursor;
        public int pageSize;
        public string nextCursor;
        public int returnedCount;
        public int totalScanned;
        public bool truncated;
        public HierarchyEntryData[] entries;
    }

    [Serializable]
    private class HierarchyEntryData
    {
        public string path;
        public string name;
        public bool activeSelf;
        public bool activeInHierarchy;
        public string tag;
        public int layer;
        public int childCount;
    }

    [Serializable]
    private class FindGameObjectsData
    {
        public string searchTerm;
        public string searchMethod;
        public int cursor;
        public int pageSize;
        public string nextCursor;
        public int returnedCount;
        public int totalMatches;
        public bool truncated;
        public string[] paths;
    }

    [Serializable]
    private class GameObjectInfoData
    {
        public string path;
        public string name;
        public bool activeSelf;
        public bool activeInHierarchy;
        public string tag;
        public int layer;
        public string parentPath;
        public Vector3Data position;
        public Vector3Data localPosition;
        public Vector3Data rotationEuler;
        public Vector3Data localRotationEuler;
        public Vector3Data localScale;
        public string[] components;
    }

    [Serializable]
    private class GameObjectFullData
    {
        public GameObjectInfoData summary;
        public ComponentSnapshotData[] componentSnapshots;
    }

    [Serializable]
    private class ComponentSnapshotData
    {
        public string componentType;
        public bool missingScript;
        public int propertyCount;
        public SerializedPropertySnapshotData[] properties;
    }

    [Serializable]
    private class SerializedPropertySnapshotData
    {
        public string path;
        public string displayName;
        public string type;
        public int depth;
        public bool isArray;
        public string value;
    }

    [Serializable]
    private class SetTransformData
    {
        public string targetPath;
        public bool worldSpace;
        public Vector3Data position;
        public Vector3Data localPosition;
        public Vector3Data rotationEuler;
        public Vector3Data localRotationEuler;
        public Vector3Data localScale;
    }

    [Serializable]
    private class ManageComponentData
    {
        public string action;
        public string targetPath;
        public string componentType;
        public bool componentPresent;
    }

    [Serializable]
    private class CreateGameObjectData
    {
        public bool created;
        public string createdPath;
        public string parentPath;
        public string primitiveType;
        public bool worldSpace;
        public Vector3Data position;
        public Vector3Data localPosition;
        public Vector3Data rotationEuler;
        public Vector3Data localRotationEuler;
        public Vector3Data localScale;
    }

    [Serializable]
    private class DeleteGameObjectData
    {
        public bool deleted;
        public string deletedPath;
    }

    [Serializable]
    private class RenameGameObjectData
    {
        public bool renamed;
        public string oldPath;
        public string newPath;
    }

    [Serializable]
    private class ParentGameObjectData
    {
        public bool reparented;
        public string childPath;
        public string parentPath;
        public bool worldSpace;
    }

    [Serializable]
    private class InstantiatePrefabInSceneData
    {
        public bool instantiated;
        public string prefabPath;
        public string instancePath;
        public string parentPath;
        public bool worldSpace;
        public Vector3Data position;
        public Vector3Data localPosition;
        public Vector3Data rotationEuler;
        public Vector3Data localRotationEuler;
        public Vector3Data localScale;
    }

    [Serializable]
    private class SetLayerData
    {
        public bool updated;
        public string targetPath;
        public string layerName;
        public int layer;
    }

    [Serializable]
    private class SetTagData
    {
        public bool updated;
        public string targetPath;
        public string tagName;
    }

    [Serializable]
    private class ListGameObjectsData
    {
        public string mode;
        public string searchTerm;
        public int cursor;
        public int pageSize;
        public string nextCursor;
        public int returnedCount;
        public int totalMatches;
        public bool truncated;
        public string[] paths;
        public GameObjectInfoData[] entries;
    }

    [Serializable]
    private class DuplicateGameObjectData
    {
        public bool duplicated;
        public string sourcePath;
        public string duplicatePath;
        public string parentPath;
        public string name;
    }

    [Serializable]
    private class CaptureGameViewData
    {
        public bool captured;
        public string outputPath;
        public string absolutePath;
        public int superSize;
        public bool isPlaying;
        public bool isPaused;
        public bool fileExistsNow;
    }

    [Serializable]
    private class AssetReferencesData
    {
        public string assetPath;
        public string mode;
        public bool recursive;
        public bool includePackages;
        public int maxCount;
        public int totalDependencies;
        public int totalReferencers;
        public bool dependenciesTruncated;
        public bool referencersTruncated;
        public string[] dependencies;
        public string[] referencers;
    }

    [Serializable]
    private class AssetDataInfo
    {
        public string assetPath;
        public bool exists;
        public bool isFolder;
        public string guid;
        public string assetType;
        public long fileSizeBytes;
        public string lastWriteUtc;
        public bool includeDependencies;
        public int dependencyCount;
        public string[] dependencies;
    }

    [Serializable]
    private class AssetsCreateData
    {
        public bool created;
        public string assetPath;
        public string guid;
        public string assetType;
        public long fileSizeBytes;
    }

    [Serializable]
    private class AssetsMaterialCreateData
    {
        public bool created;
        public string materialPath;
        public string guid;
        public string shaderName;
    }

    [Serializable]
    private class AssetsShaderListData
    {
        public string searchTerm;
        public int returnedCount;
        public int totalFound;
        public bool truncated;
        public string[] shaderNames;
    }

    [Serializable]
    private class TagLayerEntryData
    {
        public int index;
        public string name;
    }

    [Serializable]
    private class TagsLayersListData
    {
        public int tagsCount;
        public int layersCount;
        public string[] tags;
        public TagLayerEntryData[] layers;
    }

    [Serializable]
    private class SceneValidateData
    {
        public bool isValid;
        public string sceneName;
        public string scenePath;
        public bool isLoaded;
        public int rootObjectCount;
        public int gameObjectCount;
        public int inactiveObjectCount;
        public int missingScriptsCount;
        public int warningCount;
        public string[] warnings;
    }

    [Serializable]
    private class ComponentTypeEntryData
    {
        public string name;
        public string fullName;
        public string assembly;
    }

    [Serializable]
    private class ComponentListData
    {
        public string searchTerm;
        public int returnedCount;
        public bool truncated;
        public ComponentTypeEntryData[] entries;
    }

    [Serializable]
    private class ComponentGetData
    {
        public string targetPath;
        public string componentType;
        public bool missingScript;
        public int propertyCount;
        public SerializedPropertySnapshotData[] properties;
    }

    [Serializable]
    private class AssetsFindData
    {
        public string searchTerm;
        public bool includePackages;
        public int returnedCount;
        public int totalFound;
        public bool truncated;
        public string[] assetPaths;
    }

    [Serializable]
    private class AssetsCreateFolderData
    {
        public bool created;
        public string parentPath;
        public string name;
        public string folderPath;
        public string guid;
    }

    [Serializable]
    private class AssetsCopyData
    {
        public bool copied;
        public string sourcePath;
        public string destinationPath;
    }

    [Serializable]
    private class AssetsMoveData
    {
        public bool moved;
        public string sourcePath;
        public string destinationPath;
    }

    [Serializable]
    private class AssetsDeleteData
    {
        public bool deleted;
        public string assetPath;
    }

    [Serializable]
    private class EditorSelectionData
    {
        public int selectionCount;
        public string activeObjectName;
        public string activeObjectPath;
        public string[] hierarchyPaths;
        public string[] assetPaths;
    }

    [Serializable]
    private class EditorSelectionSetData
    {
        public bool updated;
        public int requestedCount;
        public int resolvedCount;
        public int missingCount;
        public string[] missingEntries;
        public EditorSelectionData selection;
    }

    [Serializable]
    private class NetActionData
    {
        public string action;
        public bool requested;
        public bool isPlaying;
        public bool hasNetworkManager;
        public bool hasGameManager;
        public bool isListening;
        public bool isServer;
        public bool isClient;
        public bool isHost;
        public string note;
    }

    [Serializable]
    private class NetStatusData
    {
        public bool isPlaying;
        public bool hasNetworkManager;
        public bool hasGameManager;
        public bool isListening;
        public bool isServer;
        public bool isClient;
        public bool isHost;
        public ulong localClientId;
        public int connectedClients;
        public ulong[] connectedClientIds;
        public string transportType;
        public string transportKind;
        public string sessionCode;
    }

    [Serializable]
    private class SpawnedNetworkObjectEntryData
    {
        public ulong networkObjectId;
        public ulong ownerClientId;
        public bool isPlayerObject;
        public string gameObjectName;
        public string scenePath;
        public string prefabHash;
    }

    [Serializable]
    private class NetSpawnedObjectsData
    {
        public int totalCount;
        public int returnedCount;
        public bool truncated;
        public SpawnedNetworkObjectEntryData[] entries;
    }

    [Serializable]
    private class PerClientRttData
    {
        public ulong clientId;
        public long rttMs;
    }

    [Serializable]
    private class NetMetricsSnapshotData
    {
        public string utc;
        public bool isPlaying;
        public bool isListening;
        public bool isServer;
        public bool isClient;
        public bool isHost;
        public long rttToServerMs;
        public int connectedClients;
        public PerClientRttData[] perClientRtt;
    }

    [Serializable]
    private class ProfilerFrameSampleData
    {
        public int sampleIndex;
        public int frameIndex;
        public int profilerFrameIndex;
        public string utc;
        public float frameTimeMs;
        public long gcTotalMemoryBytes;
        public long gcDeltaBytes;
        public int gcCollectionsDelta;
        public long monoUsedBytes;
        public long monoUsedDeltaBytes;
        public long totalAllocatedBytes;
        public long totalAllocatedDeltaBytes;
    }

    [Serializable]
    private class ProfilerCaptureStartData
    {
        public bool started;
        public string captureId;
        public string utc;
        public int maxFrames;
        public int samplesCaptured;
        public bool profilerEnabled;
        public bool profilerWasEnabledBefore;
    }

    [Serializable]
    private class ProfilerCaptureStopData
    {
        public bool stopped;
        public string captureId;
        public string utc;
        public int samplesCaptured;
        public float durationSeconds;
        public bool profilerEnabled;
        public bool profilerRestoredToPrevious;
    }

    [Serializable]
    private class ProfilerWorstFramesData
    {
        public string metric;
        public string captureId;
        public bool captureActive;
        public int requestedCount;
        public int returnedCount;
        public int totalSamples;
        public ProfilerFrameSampleData[] frames;
    }

    [Serializable]
    private class ProfilerFrameThreadData
    {
        public int threadIndex;
        public long threadId;
        public string threadName;
        public string threadGroupName;
        public int sampleCount;
        public bool selected;
    }

    [Serializable]
    private class ProfilerFrameNodeData
    {
        public int sampleIndex;
        public string name;
        public float startTimeMs;
        public float durationMs;
        public int childrenCount;
        public bool childrenTruncated;
        public ProfilerFrameNodeData[] children;
    }

    [Serializable]
    private class ProfilerFrameDetailsData
    {
        public string captureId;
        public bool captureActive;
        public int requestedSampleIndex;
        public int requestedFrameIndex;
        public int resolvedProfilerFrameIndex;
        public bool resolvedViaCaptureSample;
        public int selectedThreadIndex;
        public long selectedThreadId;
        public string selectedThreadName;
        public string selectedThreadGroupName;
        public int selectedThreadSampleCount;
        public int maxDepth;
        public int maxSamples;
        public bool truncated;
        public int returnedNodeCount;
        public ProfilerFrameSampleData frameSample;
        public ProfilerFrameThreadData[] threads;
        public ProfilerFrameNodeData[] rootSamples;
    }

    [Serializable]
    private class CreatePrefabData
    {
        public bool created;
        public string sourcePath;
        public string prefabPath;
        public string prefabName;
    }

    [Serializable]
    private class CreatePrefabVariantData
    {
        public bool created;
        public string sourcePrefabPath;
        public string variantPrefabPath;
        public string variantName;
    }

    [Serializable]
    private class DryRunData
    {
        public bool dryRun;
        public string command;
        public bool isMutationCommand;
        public string note;
        public string plannedOperation;
        public string[] estimatedAffectedPaths;
        public string previewJson;
    }

    [Serializable]
    private class DryRunPreviewData
    {
        public string command;
        public string testFilter;
        public string testNames;
        public string groupNames;
        public string categoryNames;
        public string assemblyNames;
        public string scenePath;
        public string prefabPath;
        public string targetPath;
        public string pathsCsv;
        public string parentPath;
        public string name;
        public string primitiveType;
        public string action;
        public string componentType;
        public string propertyName;
        public string value;
        public string layer;
        public string tagName;
        public string outputPath;
        public int superSize;
        public string buildTarget;
        public string buildScenes;
        public bool developmentBuild;
        public bool allowDebugging;
        public bool cleanBuild;
        public string assetPath;
        public string content;
        public bool overwrite;
        public string shaderName;
        public string joinCode;
        public bool recursive;
        public bool includePackages;
        public bool includeDependencies;
        public string mode;
        public string playModeConfig;
        public bool includePerformanceTests;
        public string captureId;
        public string baseSnapshotId;
        public string targetSnapshotId;
    }

    [Serializable]
    private class PrefabCreateObjectData
    {
        public bool created;
        public string prefabPath;
        public string createdPath;
        public string parentPath;
        public string primitiveType;
    }

    [Serializable]
    private class PrefabDeleteObjectData
    {
        public bool deleted;
        public string prefabPath;
        public string deletedPath;
    }

    [Serializable]
    private class Vector3Data
    {
        public float x;
        public float y;
        public float z;
    }

    [Serializable]
    private class MemorySnapshotData
    {
        public string snapshotId;
        public string name;
        public string utc;
        public long totalAllocatedMemoryBytes;
        public long totalReservedMemoryBytes;
        public long totalUnusedReservedMemoryBytes;
        public long monoHeapSizeBytes;
        public long monoUsedSizeBytes;
        public long gcTotalMemoryBytes;
        public int gcCollectionCount0;
        public int gcCollectionCount1;
        public int gcCollectionCount2;
        public string outputPath;
        public string outputPathAbsolute;
    }

    [Serializable]
    private class MemoryDiffData
    {
        public string baseSnapshotId;
        public string targetSnapshotId;
        public MemorySnapshotData baseSnapshot;
        public MemorySnapshotData targetSnapshot;
        public long deltaTotalAllocatedMemoryBytes;
        public long deltaTotalReservedMemoryBytes;
        public long deltaTotalUnusedReservedMemoryBytes;
        public long deltaMonoHeapSizeBytes;
        public long deltaMonoUsedSizeBytes;
        public long deltaGcTotalMemoryBytes;
        public int deltaGcCollectionCount0;
        public int deltaGcCollectionCount1;
        public int deltaGcCollectionCount2;
    }

    [Serializable]
    private class JournalEntryData
    {
        public string utc;
        public string requestId;
        public string command;
        public int statusCode;
        public bool success;
        public string errorCode;
        public string error;
        public bool idempotentReplay;
        public int durationMs;
    }

    [Serializable]
    private class TestJobState
    {
        public string jobId;
        public string status;
        public string mode;
        public long startedUnixMs;
        public long finishedUnixMs;
        public long lastUpdateUnixMs;
        public int totalTests;
        public int completedTests;
        public int passed;
        public int failed;
        public int skipped;
        public string currentTestFullName;
        public string lastFinishedTestFullName;
        public float durationSeconds;
        public string error;
        public string filterSummary;
        public TestFailureData[] failures;
        public string[] completedLeafTestNames;
    }

    [Serializable]
    private class PersistedTestJobsData
    {
        public string activeTestJobId;
        public long savedUnixMs;
        public TestJobState[] jobs;
    }

    private class BuildJobState
    {
        public string buildId;
        public string status;
        public string utc;
        public string result;
        public string message;
        public string target;
        public string outputPath;
        public string outputPathAbsolute;
        public bool developmentBuild;
        public bool allowDebugging;
        public bool cleanBuild;
        public int sceneCount;
        public string[] scenes;
        public float durationSeconds;
        public long totalSizeBytes;
        public int totalErrors;
        public int totalWarnings;
    }

    private class ProfilerCaptureSessionState
    {
        public string captureId;
        public string startedUtc;
        public double startedEditorTimeSeconds;
        public double lastSampleEditorTimeSeconds;
        public long lastGcTotalMemoryBytes;
        public int lastGcCollectionCount0;
        public int lastGcCollectionCount1;
        public int lastGcCollectionCount2;
        public long lastMonoUsedBytes;
        public long lastTotalAllocatedBytes;
        public int nextSampleIndex;
        public int maxFrames;
        public bool profilerWasEnabledBeforeStart;
        public bool profilerDriverWasEnabledBeforeStart;
        public bool profilerDriverProfileEditorBeforeStart;
        public List<ProfilerFrameSampleData> samples = new List<ProfilerFrameSampleData>();
    }

    [Serializable]
    private class TestFailureData
    {
        public string fullName;
        public string message;
    }

    private class UnityMcpTestCallbacks : ScriptableObject, ICallbacks
    {
        public void RunStarted(ITestAdaptor testsToRun)
        {
            OnTestRunStarted(testsToRun);
        }

        public void RunFinished(ITestResultAdaptor result)
        {
            OnTestRunFinished(result);
        }

        public void TestStarted(ITestAdaptor test)
        {
            OnTestStarted(test);
        }

        public void TestFinished(ITestResultAdaptor result)
        {
            OnTestFinished(result);
        }
    }

    private class IdempotencyRecord
    {
        public string key;
        public string command;
        public long createdUnixMs;
        public SimpleUnityMcpResponse response;
    }

    private enum MutationPolicy
    {
        AllowAll,
        ReadOnly,
        ConfirmWrite
    }
}
