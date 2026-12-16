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
using UnityEditor.Build.Reporting;
using UnityEditor.Compilation;
using UnityEditor.SceneManagement;
using UnityEditor.TestTools.TestRunner.Api;
using UnityEditorInternal;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.SceneManagement;

public static partial class UnityMCPServer
{
    private const string PerformanceTestGateEnvironmentVariable = "UNITY_MCP_INCLUDE_PERFORMANCE_TESTS";
    private const string PerformanceCategoryName = "Performance";
    private const string DeterministicPerformanceSuiteClassName = "DeterministicPerformanceSuiteTests";
    private const string DeterministicPerformanceSuiteMethodName = "RunDeterministicPerformanceSuite";

    private static SimpleUnityMcpResponse HandlePing(SimpleUnityMcpRequest request)
    {
        PingData data = new PingData
        {
            message = "pong",
            utc = DateTime.UtcNow.ToString("o"),
            version = ServerVersion
        };

        return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(data));
    }

    private static SimpleUnityMcpResponse HandleGetEditorState(SimpleUnityMcpRequest request)
    {
        Scene activeScene = SceneManager.GetActiveScene();
        EditorStateData data = new EditorStateData
        {
            isPlaying = EditorApplication.isPlaying,
            isCompiling = EditorApplication.isCompiling,
            isUpdating = EditorApplication.isUpdating,
            scriptCompilationFailed = EditorUtility.scriptCompilationFailed,
            activeSceneName = activeScene.name,
            activeScenePath = activeScene.path,
            selectionCount = Selection.objects?.Length ?? 0
        };

        return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(data));
    }

    private static SimpleUnityMcpResponse HandleRefresh(SimpleUnityMcpRequest request)
    {
        AssetDatabase.Refresh();

        if (request.compile)
        {
            CompilationPipeline.RequestScriptCompilation();
        }

        RefreshData data = new RefreshData
        {
            refreshTriggered = true,
            compileRequested = request.compile,
            waitForReadyRequested = request.waitForReady,
            isCompiling = EditorApplication.isCompiling,
            isUpdating = EditorApplication.isUpdating
        };

        return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(data));
    }

    private static SimpleUnityMcpResponse HandleGetConsole(SimpleUnityMcpRequest request)
    {
        if (!EnsureConsoleReflectionInitialized(out string reflectionError))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "internal_error", reflectionError);
        }

        HashSet<string> wantedTypes = ParseLogTypes(request.logTypes);
        int maxCount = Mathf.Clamp(request.count <= 0 ? 100 : request.count, 1, 500);
        string filterText = string.IsNullOrWhiteSpace(request.filterText) ? null : request.filterText.Trim();
        bool includeStacktrace = request.includeStacktrace;

        List<ConsoleEntryData> resultEntries = new List<ConsoleEntryData>(maxCount);
        object logEntry = Activator.CreateInstance(logEntryType);

        try
        {
            logStartGettingEntriesMethod.Invoke(null, null);
            int totalEntries = (int)logGetCountMethod.Invoke(null, null);

            for (int i = totalEntries - 1; i >= 0; i--)
            {
                logGetEntryMethod.Invoke(null, new[] { (object)i, logEntry });

                string normalizedType = NormalizeLogType(ReadIntField(logModeField, logEntry));
                if (!wantedTypes.Contains(normalizedType))
                {
                    continue;
                }

                string message = ReadStringField(logMessageField, logEntry);
                if (string.IsNullOrEmpty(message))
                {
                    message = ReadStringField(logConditionField, logEntry);
                }

                if (string.IsNullOrWhiteSpace(message))
                {
                    continue;
                }

                if (!string.IsNullOrEmpty(filterText) &&
                    message.IndexOf(filterText, StringComparison.OrdinalIgnoreCase) < 0)
                {
                    continue;
                }

                ConsoleEntryData entry = new ConsoleEntryData
                {
                    type = normalizedType,
                    message = GetFirstLine(message),
                    file = ReadStringField(logFileField, logEntry),
                    line = ReadIntField(logLineField, logEntry),
                    stackTrace = includeStacktrace ? ReadStackTrace(logEntry, message) : string.Empty
                };

                resultEntries.Add(entry);
                if (resultEntries.Count >= maxCount)
                {
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "internal_error", $"Failed to read console: {ex.Message}");
        }
        finally
        {
            try
            {
                logEndGettingEntriesMethod?.Invoke(null, null);
            }
            catch
            {
                // Best effort only.
            }
        }

        ConsoleEntriesData data = new ConsoleEntriesData
        {
            returnedCount = resultEntries.Count,
            entries = resultEntries.ToArray()
        };

        return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(data));
    }

    private static SimpleUnityMcpResponse HandleClearConsole(SimpleUnityMcpRequest request)
    {
        if (!EnsureConsoleReflectionInitialized(out string reflectionError))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "internal_error", reflectionError);
        }

        try
        {
            logClearMethod.Invoke(null, null);
        }
        catch (Exception ex)
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "internal_error", $"Failed to clear console: {ex.Message}");
        }

        return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(new ClearConsoleData
        {
            cleared = true
        }));
    }

    private static SimpleUnityMcpResponse HandleRunTests(SimpleUnityMcpRequest request)
    {
        TestMode mode = ParseTestMode(request.mode);
        if (IsPerformanceModeConflict(
                mode,
                request.includePerformanceTests,
                targetsPerformanceSuite: true))
        {
            return SimpleUnityMcpResponse.CreateError(
                request.requestId,
                "validation_error",
                "DeterministicPerformanceSuiteTests is a PlayMode test. Re-run with mode=PlayMode.");
        }

        Filter filter = new Filter
        {
            testMode = mode
        };

        return StartTestRun(
            request,
            mode,
            filter,
            filtered: false,
            filterSummary: string.Empty,
            includePerformanceTests: request.includePerformanceTests);
    }

    private static SimpleUnityMcpResponse HandleRunTestsFiltered(SimpleUnityMcpRequest request)
    {
        TestMode mode = ParseTestMode(request.mode);
        string[] testNames = ParseCsvList(request.testNames);
        string[] groupNames = ParseCsvList(request.groupNames);
        string[] categoryNames = ParseCsvList(request.categoryNames);
        string[] assemblyNames = ParseCsvList(request.assemblyNames);

        if (!string.IsNullOrWhiteSpace(request.testFilter))
        {
            groupNames = MergeUnique(groupNames, new[] { request.testFilter.Trim() });
        }

        if (testNames.Length == 0 && groupNames.Length == 0 && categoryNames.Length == 0 && assemblyNames.Length == 0)
        {
            return SimpleUnityMcpResponse.CreateError(
                request.requestId,
                "validation_error",
                "run_tests_filtered requires at least one filter: testNames, groupNames, categoryNames, assemblyNames, or testFilter.");
        }

        bool targetsPerformanceSuite = IsPerformanceFilterConflict(
            testNames,
            groupNames,
            categoryNames,
            assemblyNames);
        if (!request.includePerformanceTests && targetsPerformanceSuite)
        {
            return SimpleUnityMcpResponse.CreateError(
                request.requestId,
                "validation_error",
                "Filtered request targets performance tests, but includePerformanceTests is false. Re-run with includePerformanceTests=true.");
        }

        if (IsPerformanceModeConflict(
                mode,
                request.includePerformanceTests,
                targetsPerformanceSuite))
        {
            return SimpleUnityMcpResponse.CreateError(
                request.requestId,
                "validation_error",
                "DeterministicPerformanceSuiteTests is a PlayMode test. Re-run with mode=PlayMode.");
        }

        Filter filter = new Filter
        {
            testMode = mode,
            testNames = testNames.Length > 0 ? testNames : null,
            groupNames = groupNames.Length > 0 ? groupNames : null,
            categoryNames = categoryNames.Length > 0 ? categoryNames : null,
            assemblyNames = assemblyNames.Length > 0 ? assemblyNames : null
        };

        string filterSummary = BuildTestFilterSummary(request);
        return StartTestRun(
            request,
            mode,
            filter,
            filtered: true,
            filterSummary: filterSummary,
            includePerformanceTests: request.includePerformanceTests);
    }

    private static SimpleUnityMcpResponse GetTestRunReadinessError(
        string requestId, bool playingOrTransitioning, bool compilingOrUpdating, bool scriptCompilationFailed)
    {
        if (playingOrTransitioning)
        {
            return SimpleUnityMcpResponse.CreateError(
                requestId,
                "busy",
                "Cannot start tests while editor is in play mode (or transitioning play mode). Stop play mode and retry.");
        }

        if (compilingOrUpdating)
        {
            return SimpleUnityMcpResponse.CreateError(
                requestId,
                "busy",
                "Editor is compiling or updating. Try again after editor is ready.");
        }

        // Unity can still run the last successfully compiled assemblies after a failed compile.
        if (scriptCompilationFailed)
        {
            return SimpleUnityMcpResponse.CreateError(
                requestId,
                "compilation_failed",
                "Script compilation failed. Use get_console with logTypes=error to inspect the errors. " +
                "Fix them, call refresh and wait for successful compilation before retrying.");
        }

        return null;
    }

    private static SimpleUnityMcpResponse StartTestRun(
        SimpleUnityMcpRequest request,
        TestMode mode,
        Filter filter,
        bool filtered,
        string filterSummary,
        bool includePerformanceTests)
    {
        SimpleUnityMcpResponse readinessError = GetTestRunReadinessError(
            request.requestId,
            EditorApplication.isPlaying || EditorApplication.isPlayingOrWillChangePlaymode,
            EditorApplication.isCompiling || EditorApplication.isUpdating,
            EditorUtility.scriptCompilationFailed);
        if (readinessError != null)
        {
            return readinessError;
        }

        if (!EnsureTestRunnerInitialized(out string error))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "internal_error", error);
        }

        if (!TryAutoSaveDirtyOpenScenes(out string autoSaveError))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "dirty_scene", autoSaveError);
        }

        string jobId = Guid.NewGuid().ToString("N");
        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        const long staleRunningJobTimeoutMs = 120000;
        string effectiveFilterSummary = AppendPerformanceFlagToFilterSummary(filterSummary, includePerformanceTests);

        lock (TestSyncRoot)
        {
            if (!string.IsNullOrEmpty(activeTestJobId) && TestJobs.TryGetValue(activeTestJobId, out TestJobState active))
            {
                if (string.Equals(active.status, "running", StringComparison.OrdinalIgnoreCase))
                {
                    TryFinalizeRunningJobFromLatestResultsLocked(active);
                    if (string.Equals(active.status, "running", StringComparison.OrdinalIgnoreCase))
                    {
                        bool staleRunningJob =
                            active.lastUpdateUnixMs > 0 &&
                            nowMs - active.lastUpdateUnixMs >= staleRunningJobTimeoutMs;

                        if (!staleRunningJob)
                        {
                            return SimpleUnityMcpResponse.CreateError(request.requestId, "busy", $"A test job is already running: {activeTestJobId}");
                        }

                        active.status = "interrupted";
                        active.finishedUnixMs = nowMs;
                        active.lastUpdateUnixMs = nowMs;
                        active.currentTestFullName = string.Empty;
                        if (string.IsNullOrWhiteSpace(active.error))
                        {
                            active.error = "Test run marked interrupted because it was stale (no updates for 120s).";
                        }

                        activeTestJobId = null;
                    }
                }
            }

            TestJobState job = new TestJobState
            {
                jobId = jobId,
                status = "running",
                mode = mode.ToString(),
                startedUnixMs = nowMs,
                lastUpdateUnixMs = nowMs,
                currentTestFullName = string.Empty,
                lastFinishedTestFullName = string.Empty,
                error = string.Empty,
                totalTests = 0,
                completedTests = 0,
                passed = 0,
                failed = 0,
                skipped = 0,
                durationSeconds = 0f,
                filterSummary = effectiveFilterSummary,
                failures = new TestFailureData[0],
                completedLeafTestNames = new string[0]
            };

            TestJobs[jobId] = job;
            activeTestJobId = jobId;
            TrimOldTestJobsLocked();
            PersistTestJobsLocked();
        }

        try
        {
            ApplyPerformanceTestGate(includePerformanceTests);
            TryDeleteDefaultTestResultsFile();
            ExecutionSettings settings = new ExecutionSettings(filter);
            testRunnerApi.Execute(settings);
        }
        catch (Exception ex)
        {
            lock (TestSyncRoot)
            {
                if (TestJobs.TryGetValue(jobId, out TestJobState job))
                {
                    job.status = "failed";
                    job.finishedUnixMs = nowMs;
                    job.lastUpdateUnixMs = nowMs;
                    job.error = ex.Message;
                }

                activeTestJobId = null;
                PersistTestJobsLocked();
            }

            return SimpleUnityMcpResponse.CreateError(request.requestId, "internal_error", $"Failed to start test run: {ex.Message}");
        }

        return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(new RunTestsData
        {
            jobId = jobId,
            status = "running",
            mode = mode.ToString(),
            filtered = filtered,
            filterSummary = effectiveFilterSummary
        }));
    }

    private static SimpleUnityMcpResponse HandleGetTestJob(SimpleUnityMcpRequest request)
    {
        TestJobState snapshot;
        lock (TestSyncRoot)
        {
            string requestedId = string.IsNullOrWhiteSpace(request.jobId) ? activeTestJobId : request.jobId.Trim();
            if (string.IsNullOrWhiteSpace(requestedId) || !TestJobs.TryGetValue(requestedId, out TestJobState state))
            {
                return SimpleUnityMcpResponse.CreateError(request.requestId, "not_found", "Test job not found.");
            }

            if (string.Equals(state.status, "running", StringComparison.OrdinalIgnoreCase))
            {
                TryFinalizeRunningJobFromLatestResultsLocked(state);
            }

            snapshot = CloneJobState(state);
        }

        return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(snapshot));
    }

    private static SimpleUnityMcpResponse HandleBuildPlayer(SimpleUnityMcpRequest request)
    {
        if (EditorApplication.isCompiling || EditorApplication.isUpdating)
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "busy", "Editor is compiling or updating. Try again after editor is ready.");
        }

        if (BuildPipeline.isBuildingPlayer)
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "busy", "A player build is already in progress.");
        }

        if (!TryParseBuildTarget(request.buildTarget, out BuildTarget target, out string targetError))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", targetError);
        }

        string[] scenes = ResolveBuildScenes(request.buildScenes, out string sceneError);
        if (!string.IsNullOrEmpty(sceneError))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", sceneError);
        }

        if (scenes == null || scenes.Length == 0)
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "No scenes resolved for build.");
        }

        string absoluteOutputPath = ResolveBuildOutputPath(target, request.outputPath);
        if (string.IsNullOrWhiteSpace(absoluteOutputPath))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "Failed to resolve output path for build.");
        }

        string outputDirectory = Path.GetDirectoryName(absoluteOutputPath);
        if (!string.IsNullOrWhiteSpace(outputDirectory) && !Directory.Exists(outputDirectory))
        {
            Directory.CreateDirectory(outputDirectory);
        }

        BuildOptions buildOptions = BuildOptions.None;
        if (request.developmentBuild)
        {
            buildOptions |= BuildOptions.Development;
        }

        if (request.allowDebugging)
        {
            buildOptions |= BuildOptions.AllowDebugging;
        }

        if (request.cleanBuild)
        {
            TryAppendBuildOption(ref buildOptions, "CleanBuildCache");
        }

        BuildPlayerOptions options = new BuildPlayerOptions
        {
            scenes = scenes,
            target = target,
            locationPathName = absoluteOutputPath,
            options = buildOptions
        };

        string buildId = Guid.NewGuid().ToString("N");
        lock (BuildSyncRoot)
        {
            activeBuildJobId = buildId;
        }

        BuildJobState buildJob = new BuildJobState
        {
            buildId = buildId,
            status = "running",
            utc = DateTime.UtcNow.ToString("o"),
            result = "Unknown",
            message = string.Empty,
            target = target.ToString(),
            outputPath = MakePathProjectRelative(absoluteOutputPath),
            outputPathAbsolute = absoluteOutputPath,
            developmentBuild = request.developmentBuild,
            allowDebugging = request.allowDebugging,
            cleanBuild = request.cleanBuild,
            sceneCount = scenes.Length,
            scenes = scenes,
            durationSeconds = 0f,
            totalSizeBytes = 0,
            totalErrors = 0,
            totalWarnings = 0
        };

        try
        {
            BuildReport report = BuildPipeline.BuildPlayer(options);
            if (report == null)
            {
                buildJob.status = "failed";
                buildJob.result = "Unknown";
                buildJob.message = "BuildPipeline.BuildPlayer returned null report.";
            }
            else
            {
                BuildSummary summary = report.summary;
                buildJob.result = summary.result.ToString();
                buildJob.status = summary.result == BuildResult.Succeeded ? "succeeded" : "failed";
                buildJob.message = summary.result == BuildResult.Succeeded ? "Build completed." : "Build failed.";
                buildJob.durationSeconds = (float)summary.totalTime.TotalSeconds;
                buildJob.totalSizeBytes = summary.totalSize > long.MaxValue ? long.MaxValue : (long)summary.totalSize;
                buildJob.totalErrors = summary.totalErrors;
                buildJob.totalWarnings = summary.totalWarnings;
                if (!string.IsNullOrWhiteSpace(summary.outputPath))
                {
                    buildJob.outputPathAbsolute = summary.outputPath;
                    buildJob.outputPath = MakePathProjectRelative(summary.outputPath);
                }
            }
        }
        catch (Exception ex)
        {
            buildJob.status = "failed";
            buildJob.result = "Exception";
            buildJob.message = ex.Message;
        }
        finally
        {
            lock (BuildSyncRoot)
            {
                activeBuildJobId = null;
                lastBuildJob = buildJob;
            }
        }

        BuildPlayerData data = BuildPlayerDataFromState(buildJob);
        return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(data));
    }

    private static SimpleUnityMcpResponse HandleBuildStatus(SimpleUnityMcpRequest request)
    {
        BuildJobState buildState;
        string activeId;
        lock (BuildSyncRoot)
        {
            activeId = activeBuildJobId ?? string.Empty;
            buildState = lastBuildJob;
        }

        BuildStatusData data = new BuildStatusData
        {
            isBuildingPlayer = BuildPipeline.isBuildingPlayer,
            hasActiveBuild = !string.IsNullOrWhiteSpace(activeId),
            activeBuildId = activeId,
            hasLastBuild = buildState != null,
            lastBuild = buildState == null ? null : BuildPlayerDataFromState(buildState)
        };

        return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(data));
    }

    private static SimpleUnityMcpResponse HandleOpenTestResults(SimpleUnityMcpRequest request)
    {
        string path = ResolveTestResultsPath(request.outputPath);
        if (string.IsNullOrWhiteSpace(path))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "not_found", "TestResults.xml was not found. Run tests first or provide outputPath.");
        }

        string absolutePath = Path.GetFullPath(path);
        if (!File.Exists(absolutePath))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "not_found", $"Test results file does not exist: {absolutePath}");
        }

        if (request.dryRun)
        {
            OpenTestResultsData dryRunData = new OpenTestResultsData
            {
                opened = false,
                exists = true,
                dryRun = true,
                resolvedPath = MakePathProjectRelative(absolutePath),
                resolvedPathAbsolute = absolutePath,
                note = "Dry-run mode: results file was resolved but not opened."
            };

            return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(dryRunData));
        }

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = absolutePath,
                UseShellExecute = true
            });
        }
        catch
        {
            try
            {
                EditorUtility.RevealInFinder(absolutePath);
            }
            catch (Exception ex)
            {
                return SimpleUnityMcpResponse.CreateError(request.requestId, "internal_error", $"Failed to open test results file: {ex.Message}");
            }
        }

        OpenTestResultsData data = new OpenTestResultsData
        {
            opened = true,
            exists = true,
            dryRun = false,
            resolvedPath = MakePathProjectRelative(absolutePath),
            resolvedPathAbsolute = absolutePath,
            note = "Opened test results with the system default app (or revealed in file explorer fallback)."
        };

        return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(data));
    }

    private static string[] ParseCsvList(string csv)
    {
        if (string.IsNullOrWhiteSpace(csv))
        {
            return new string[0];
        }

        string[] parts = csv.Split(new[] { ',', ';', '\n', '\r', '\t' }, StringSplitOptions.RemoveEmptyEntries);
        List<string> values = new List<string>(parts.Length);
        for (int i = 0; i < parts.Length; i++)
        {
            string value = parts[i].Trim();
            if (string.IsNullOrEmpty(value))
            {
                continue;
            }

            bool exists = false;
            for (int j = 0; j < values.Count; j++)
            {
                if (string.Equals(values[j], value, StringComparison.OrdinalIgnoreCase))
                {
                    exists = true;
                    break;
                }
            }

            if (!exists)
            {
                values.Add(value);
            }
        }

        return values.ToArray();
    }

    private static string[] MergeUnique(string[] left, string[] right)
    {
        List<string> values = new List<string>();
        if (left != null)
        {
            values.AddRange(left);
        }

        if (right != null)
        {
            for (int i = 0; i < right.Length; i++)
            {
                string value = right[i];
                if (string.IsNullOrWhiteSpace(value))
                {
                    continue;
                }

                bool exists = false;
                for (int j = 0; j < values.Count; j++)
                {
                    if (string.Equals(values[j], value, StringComparison.OrdinalIgnoreCase))
                    {
                        exists = true;
                        break;
                    }
                }

                if (!exists)
                {
                    values.Add(value);
                }
            }
        }

        return values.ToArray();
    }

    private static string BuildTestFilterSummary(SimpleUnityMcpRequest request)
    {
        List<string> parts = new List<string>(5);

        string[] testNames = ParseCsvList(request?.testNames);
        if (testNames.Length > 0)
        {
            parts.Add($"testNames={string.Join("|", testNames)}");
        }

        string[] groupNames = ParseCsvList(request?.groupNames);
        if (!string.IsNullOrWhiteSpace(request?.testFilter))
        {
            groupNames = MergeUnique(groupNames, new[] { request.testFilter.Trim() });
        }

        if (groupNames.Length > 0)
        {
            parts.Add($"groupNames={string.Join("|", groupNames)}");
        }

        string[] categoryNames = ParseCsvList(request?.categoryNames);
        if (categoryNames.Length > 0)
        {
            parts.Add($"categoryNames={string.Join("|", categoryNames)}");
        }

        string[] assemblyNames = ParseCsvList(request?.assemblyNames);
        if (assemblyNames.Length > 0)
        {
            parts.Add($"assemblyNames={string.Join("|", assemblyNames)}");
        }

        return parts.Count == 0 ? "<none>" : string.Join("; ", parts);
    }

    private static bool IsPerformanceFilterConflict(string[] testNames, string[] groupNames, string[] categoryNames, string[] assemblyNames)
    {
        _ = assemblyNames;
        return ContainsDeterministicPerformanceSuiteToken(testNames) ||
               ContainsDeterministicPerformanceSuiteToken(groupNames) ||
               ContainsExactPerformanceCategory(categoryNames);
    }

    private static bool IsPerformanceModeConflict(
        TestMode mode,
        bool includePerformanceTests,
        bool targetsPerformanceSuite)
    {
        return includePerformanceTests &&
               targetsPerformanceSuite &&
               mode != TestMode.PlayMode;
    }

    private static bool ContainsDeterministicPerformanceSuiteToken(string[] values)
    {
        if (values == null || values.Length == 0)
        {
            return false;
        }

        for (int i = 0; i < values.Length; i++)
        {
            if (IsDeterministicPerformanceSuiteToken(values[i]))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsDeterministicPerformanceSuiteToken(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        string normalized = value.Trim();
        string suiteAndMethod = $"{DeterministicPerformanceSuiteClassName}.{DeterministicPerformanceSuiteMethodName}";
        return string.Equals(normalized, DeterministicPerformanceSuiteClassName, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(normalized, DeterministicPerformanceSuiteMethodName, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(normalized, suiteAndMethod, StringComparison.OrdinalIgnoreCase) ||
               normalized.EndsWith($".{DeterministicPerformanceSuiteClassName}", StringComparison.OrdinalIgnoreCase) ||
               normalized.EndsWith($".{suiteAndMethod}", StringComparison.OrdinalIgnoreCase);
    }

    private static bool ContainsExactPerformanceCategory(string[] values)
    {
        if (values == null || values.Length == 0)
        {
            return false;
        }

        for (int i = 0; i < values.Length; i++)
        {
            string value = values[i];
            if (string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            string normalized = value.Trim();
            if (string.Equals(normalized, PerformanceCategoryName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string AppendPerformanceFlagToFilterSummary(string filterSummary, bool includePerformanceTests)
    {
        string normalizedSummary = string.IsNullOrWhiteSpace(filterSummary) ? "<none>" : filterSummary;
        return $"{normalizedSummary}; includePerformanceTests={(includePerformanceTests ? "true" : "false")}";
    }

    private static void ApplyPerformanceTestGate(bool includePerformanceTests)
    {
        Environment.SetEnvironmentVariable(PerformanceTestGateEnvironmentVariable, includePerformanceTests ? "1" : "0");
    }

    private static bool TryParseBuildTarget(string targetText, out BuildTarget target, out string error)
    {
        if (string.IsNullOrWhiteSpace(targetText))
        {
            target = EditorUserBuildSettings.activeBuildTarget;
        }
        else if (!Enum.TryParse(targetText.Trim(), true, out target))
        {
            error = $"Unknown buildTarget '{targetText}'.";
            return false;
        }

        BuildTargetGroup group = BuildPipeline.GetBuildTargetGroup(target);
        if (group == BuildTargetGroup.Unknown || !BuildPipeline.IsBuildTargetSupported(group, target))
        {
            error = $"Build target '{target}' is not supported by this Unity Editor installation. Install the matching platform module or choose another target.";
            return false;
        }

        error = string.Empty;
        return true;
    }

    private static string[] ResolveBuildScenes(string buildScenesCsv, out string error)
    {
        List<string> result = new List<string>(8);

        string[] explicitScenes = ParseCsvList(buildScenesCsv);
        if (explicitScenes.Length == 0)
        {
            EditorBuildSettingsScene[] buildScenes = EditorBuildSettings.scenes;
            for (int i = 0; i < buildScenes.Length; i++)
            {
                EditorBuildSettingsScene scene = buildScenes[i];
                if (scene != null && scene.enabled && !string.IsNullOrWhiteSpace(scene.path))
                {
                    result.Add(scene.path.Trim());
                }
            }
        }
        else
        {
            for (int i = 0; i < explicitScenes.Length; i++)
            {
                string scenePath = explicitScenes[i].Replace('\\', '/').Trim();
                if (Path.IsPathRooted(scenePath))
                {
                    scenePath = MakePathProjectRelative(scenePath);
                }

                if (!scenePath.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase))
                {
                    error = $"Invalid build scene path '{explicitScenes[i]}'. Expected project asset path under Assets/.";
                    return null;
                }

                if (!File.Exists(Path.Combine(Directory.GetCurrentDirectory(), scenePath)))
                {
                    error = $"Build scene path does not exist: {scenePath}";
                    return null;
                }

                result.Add(scenePath);
            }
        }

        if (result.Count == 0)
        {
            error = "No enabled build scenes found.";
            return null;
        }

        error = string.Empty;
        return result.ToArray();
    }

    private static string ResolveBuildOutputPath(BuildTarget target, string outputPath)
    {
        string path = outputPath;
        if (string.IsNullOrWhiteSpace(path))
        {
            string productName = SanitizeBuildFileName(Application.productName);
            path = Path.Combine("Builds", target.ToString(), GetDefaultBuildOutputName(target, productName));
        }

        path = path.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
        if (!Path.IsPathRooted(path))
        {
            path = Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), path));
        }
        else
        {
            path = Path.GetFullPath(path);
        }

        if (target == BuildTarget.StandaloneWindows64 || target == BuildTarget.StandaloneWindows)
        {
            string extension = Path.GetExtension(path);
            if (!string.Equals(extension, ".exe", StringComparison.OrdinalIgnoreCase))
            {
                path = Path.ChangeExtension(path, ".exe");
            }
        }

        return path;
    }

    private static string GetDefaultBuildOutputName(BuildTarget target, string productName)
    {
        switch (target)
        {
            case BuildTarget.StandaloneWindows:
            case BuildTarget.StandaloneWindows64:
                return productName + ".exe";
            case BuildTarget.StandaloneOSX:
                return productName + ".app";
            case BuildTarget.Android:
                return productName + ".apk";
            default:
                return productName;
        }
    }

    private static string SanitizeBuildFileName(string value)
    {
        string candidate = string.IsNullOrWhiteSpace(value) ? "UnityPlayer" : value.Trim();
        char[] invalidCharacters = Path.GetInvalidFileNameChars();
        for (int i = 0; i < invalidCharacters.Length; i++)
        {
            candidate = candidate.Replace(invalidCharacters[i], '_');
        }

        return string.IsNullOrWhiteSpace(candidate) ? "UnityPlayer" : candidate;
    }

    private static void TryAppendBuildOption(ref BuildOptions options, string buildOptionName)
    {
        if (Enum.TryParse(buildOptionName, true, out BuildOptions parsed))
        {
            options |= parsed;
        }
    }

    private static string MakePathProjectRelative(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        string absolutePath = Path.GetFullPath(path);
        string projectRoot = Path.GetFullPath(Directory.GetCurrentDirectory());
        if (!absolutePath.StartsWith(projectRoot, StringComparison.OrdinalIgnoreCase))
        {
            return absolutePath.Replace('\\', '/');
        }

        string relative = absolutePath.Substring(projectRoot.Length);
        relative = relative.TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return relative.Replace('\\', '/');
    }

    private static string ResolveTestResultsPath(string explicitPath)
    {
        List<string> candidates = new List<string>(4);
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            string candidate = explicitPath.Trim();
            if (!Path.IsPathRooted(candidate))
            {
                candidate = Path.Combine(Directory.GetCurrentDirectory(), candidate);
            }

            candidates.Add(Path.GetFullPath(candidate));
        }
        else
        {
            candidates.Add(Path.Combine(Directory.GetCurrentDirectory(), "TestResults.xml"));
            candidates.Add(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Low",
                Application.companyName,
                Application.productName,
                "TestResults.xml"));
        }

        for (int i = 0; i < candidates.Count; i++)
        {
            if (File.Exists(candidates[i]))
            {
                return candidates[i];
            }
        }

        if (string.IsNullOrWhiteSpace(explicitPath))
        {
            string localLowDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Low",
                Application.companyName,
                Application.productName);
            if (Directory.Exists(localLowDir))
            {
                string[] matches = Directory.GetFiles(localLowDir, "TestResults*.xml", SearchOption.TopDirectoryOnly);
                if (matches.Length > 0)
                {
                    Array.Sort(matches, (a, b) =>
                    {
                        DateTime aTime = File.GetLastWriteTimeUtc(a);
                        DateTime bTime = File.GetLastWriteTimeUtc(b);
                        return bTime.CompareTo(aTime);
                    });

                    return matches[0];
                }
            }
        }

        return string.Empty;
    }

    private static bool TryResolveOpenedScene(string scenePathOrName, out Scene scene)
    {
        scene = default;
        if (string.IsNullOrWhiteSpace(scenePathOrName))
        {
            return false;
        }

        string requested = scenePathOrName.Trim();
        for (int i = 0; i < SceneManager.sceneCount; i++)
        {
            Scene candidate = SceneManager.GetSceneAt(i);
            if (candidate.path.Equals(requested, StringComparison.OrdinalIgnoreCase) ||
                candidate.name.Equals(requested, StringComparison.OrdinalIgnoreCase))
            {
                scene = candidate;
                return true;
            }
        }

        return false;
    }

    private static bool TryNormalizeSceneAssetPath(string rawPath, out string scenePath, out string error)
    {
        scenePath = string.Empty;
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            error = "scenePath is required.";
            return false;
        }

        string normalized = rawPath.Trim().Replace('\\', '/');
        if (Path.IsPathRooted(normalized))
        {
            normalized = MakePathProjectRelative(normalized);
        }

        if (!normalized.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase))
        {
            error = $"scenePath must be under Assets/: {rawPath}";
            return false;
        }

        if (!normalized.EndsWith(".unity", StringComparison.OrdinalIgnoreCase))
        {
            normalized += ".unity";
        }

        scenePath = normalized;
        return true;
    }

    private static bool TryCreateUntitledBackupPath(out string backupScenePath, out string error)
    {
        backupScenePath = string.Empty;
        error = string.Empty;

        string backupFolder = "Assets/__UnityMcpAutoSavedScenes";
        try
        {
            string absoluteFolder = Path.Combine(Directory.GetCurrentDirectory(), backupFolder.Replace('/', Path.DirectorySeparatorChar));
            if (!Directory.Exists(absoluteFolder))
            {
                Directory.CreateDirectory(absoluteFolder);
            }
        }
        catch (Exception ex)
        {
            error = $"Failed to prepare backup scene directory: {ex.Message}";
            return false;
        }

        for (int i = 0; i < 10; i++)
        {
            string candidate = $"{backupFolder}/UntitledBackup_{DateTime.UtcNow:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N").Substring(0, 8)}.unity";
            if (AssetDatabase.LoadAssetAtPath<SceneAsset>(candidate) == null)
            {
                backupScenePath = candidate;
                return true;
            }
        }

        error = "Failed to allocate a unique backup scene path.";
        return false;
    }

    private static bool IsAssetsWritablePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        string normalized = NormalizeAssetPath(path);
        return string.Equals(normalized, "Assets", StringComparison.OrdinalIgnoreCase) ||
               normalized.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase);
    }

    private static bool AssetPathExists(string assetPath)
    {
        if (string.IsNullOrWhiteSpace(assetPath))
        {
            return false;
        }

        if (AssetDatabase.IsValidFolder(assetPath))
        {
            return true;
        }

        if (AssetDatabase.LoadMainAssetAtPath(assetPath) != null)
        {
            return true;
        }

        string absolutePath = Path.Combine(Directory.GetCurrentDirectory(), assetPath.Replace('/', Path.DirectorySeparatorChar));
        return File.Exists(absolutePath) || Directory.Exists(absolutePath);
    }

    private static EditorSelectionData BuildEditorSelectionData(UnityEngine.Object[] objects)
    {
        UnityEngine.Object[] values = objects ?? new UnityEngine.Object[0];
        List<string> hierarchyPaths = new List<string>(values.Length);
        List<string> assetPaths = new List<string>(values.Length);
        string activeName = string.Empty;
        string activePath = string.Empty;

        for (int i = 0; i < values.Length; i++)
        {
            UnityEngine.Object value = values[i];
            if (value == null)
            {
                continue;
            }

            string path = string.Empty;
            bool isHierarchyPath = TryGetHierarchyPath(value, out string hierarchyPath);
            if (isHierarchyPath)
            {
                path = hierarchyPath;
                hierarchyPaths.Add(hierarchyPath);
            }
            else
            {
                string assetPath = AssetDatabase.GetAssetPath(value);
                if (!string.IsNullOrWhiteSpace(assetPath))
                {
                    path = assetPath;
                    assetPaths.Add(assetPath);
                }
            }

            if (string.IsNullOrWhiteSpace(activeName))
            {
                activeName = value.name ?? string.Empty;
                activePath = path;
            }
        }

        return new EditorSelectionData
        {
            selectionCount = values.Length,
            activeObjectName = activeName,
            activeObjectPath = activePath,
            hierarchyPaths = hierarchyPaths.ToArray(),
            assetPaths = assetPaths.ToArray()
        };
    }

    private static bool TryGetHierarchyPath(UnityEngine.Object value, out string hierarchyPath)
    {
        hierarchyPath = string.Empty;
        if (value == null)
        {
            return false;
        }

        if (value is GameObject gameObject)
        {
            hierarchyPath = BuildGameObjectPath(gameObject);
            return !string.IsNullOrWhiteSpace(hierarchyPath);
        }

        if (value is Component component && component.gameObject != null)
        {
            hierarchyPath = BuildGameObjectPath(component.gameObject);
            return !string.IsNullOrWhiteSpace(hierarchyPath);
        }

        return false;
    }

    private static BuildPlayerData BuildPlayerDataFromState(BuildJobState state)
    {
        if (state == null)
        {
            return null;
        }

        return new BuildPlayerData
        {
            buildId = state.buildId ?? string.Empty,
            status = state.status ?? string.Empty,
            utc = state.utc ?? string.Empty,
            result = state.result ?? string.Empty,
            message = state.message ?? string.Empty,
            target = state.target ?? string.Empty,
            outputPath = state.outputPath ?? string.Empty,
            outputPathAbsolute = state.outputPathAbsolute ?? string.Empty,
            developmentBuild = state.developmentBuild,
            allowDebugging = state.allowDebugging,
            cleanBuild = state.cleanBuild,
            sceneCount = state.sceneCount,
            scenes = state.scenes == null ? new string[0] : (string[])state.scenes.Clone(),
            durationSeconds = state.durationSeconds,
            totalSizeBytes = state.totalSizeBytes,
            totalErrors = state.totalErrors,
            totalWarnings = state.totalWarnings
        };
    }

    private static SimpleUnityMcpResponse HandleSceneLoad(SimpleUnityMcpRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.scenePath))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "scenePath is required.");
        }

        string scenePath = request.scenePath.Trim();
        try
        {
            if (!TryAutoSaveDirtyOpenScenes(out string autoSaveError))
            {
                return SimpleUnityMcpResponse.CreateError(request.requestId, "dirty_scene", autoSaveError);
            }

            Scene scene = EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Single);
            SceneLoadData data = new SceneLoadData
            {
                sceneName = scene.name,
                scenePath = scene.path,
                loaded = scene.IsValid()
            };

            return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(data));
        }
        catch (Exception ex)
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "internal_error", $"Failed to load scene '{scenePath}': {ex.Message}");
        }
    }

    private static SimpleUnityMcpResponse HandleSceneCreate(SimpleUnityMcpRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.scenePath))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "scenePath is required.");
        }

        if (!TryNormalizeSceneAssetPath(request.scenePath, out string scenePath, out string pathError))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", pathError);
        }

        if (AssetDatabase.LoadAssetAtPath<SceneAsset>(scenePath) != null)
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "conflict", $"Scene already exists: {scenePath}");
        }

        string absolutePath = Path.Combine(Directory.GetCurrentDirectory(), scenePath.Replace('/', Path.DirectorySeparatorChar));
        try
        {
            string directory = Path.GetDirectoryName(absolutePath);
            if (!string.IsNullOrWhiteSpace(directory) && !Directory.Exists(directory))
            {
                Directory.CreateDirectory(directory);
            }
        }
        catch (Exception ex)
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "internal_error", $"Failed to prepare scene directory: {ex.Message}");
        }

        Scene untitledScene = default;
        for (int i = 0; i < SceneManager.sceneCount; i++)
        {
            Scene candidate = SceneManager.GetSceneAt(i);
            if (candidate.IsValid() && candidate.isLoaded && string.IsNullOrWhiteSpace(candidate.path))
            {
                untitledScene = candidate;
                break;
            }
        }

        if (untitledScene.IsValid())
        {
            // Unity cannot create additive scenes while the active scene is untitled.
            // Reuse an empty untitled scene by saving it to the requested path.
            if (untitledScene.rootCount == 0)
            {
                try
                {
                    if (!EditorSceneManager.SaveScene(untitledScene, scenePath, false))
                    {
                        return SimpleUnityMcpResponse.CreateError(request.requestId, "internal_error", $"Unity returned save=false for scene '{scenePath}'.");
                    }

                    AssetDatabase.Refresh();
                    string activeSceneName = Path.GetFileNameWithoutExtension(scenePath);
                    SceneCreateData fromUntitled = new SceneCreateData
                    {
                        created = true,
                        sceneName = activeSceneName,
                        scenePath = scenePath
                    };

                    return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(fromUntitled));
                }
                catch (Exception ex)
                {
                    return SimpleUnityMcpResponse.CreateError(request.requestId, "internal_error", $"Failed to create scene '{scenePath}': {ex.Message}");
                }
            }

            if (!TryCreateUntitledBackupPath(out string backupPath, out string backupPathError))
            {
                return SimpleUnityMcpResponse.CreateError(request.requestId, "internal_error", backupPathError);
            }

            try
            {
                if (!EditorSceneManager.SaveScene(untitledScene, backupPath, false))
                {
                    return SimpleUnityMcpResponse.CreateError(request.requestId, "internal_error", $"Failed to auto-save untitled scene to '{backupPath}'.");
                }
            }
            catch (Exception ex)
            {
                return SimpleUnityMcpResponse.CreateError(request.requestId, "internal_error", $"Failed to auto-save untitled scene: {ex.Message}");
            }
        }

        Scene scene = default;
        try
        {
            scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
            if (!EditorSceneManager.SaveScene(scene, scenePath, false))
            {
                return SimpleUnityMcpResponse.CreateError(request.requestId, "internal_error", $"Unity returned save=false for scene '{scenePath}'.");
            }
        }
        catch (Exception ex)
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "internal_error", $"Failed to create scene '{scenePath}': {ex.Message}");
        }
        finally
        {
            if (scene.IsValid() && scene.isLoaded)
            {
                try
                {
                    EditorSceneManager.CloseScene(scene, true);
                }
                catch
                {
                    // Best effort only.
                }
            }
        }

        AssetDatabase.Refresh();
        string sceneName = Path.GetFileNameWithoutExtension(scenePath);
        SceneCreateData data = new SceneCreateData
        {
            created = true,
            sceneName = sceneName,
            scenePath = scenePath
        };

        return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(data));
    }

    private static SimpleUnityMcpResponse HandleSceneGetData(SimpleUnityMcpRequest request)
    {
        Scene scene;
        if (string.IsNullOrWhiteSpace(request.scenePath))
        {
            scene = SceneManager.GetActiveScene();
            if (!scene.IsValid())
            {
                return SimpleUnityMcpResponse.CreateError(request.requestId, "not_found", "Active scene is invalid.");
            }
        }
        else
        {
            string requested = request.scenePath.Trim();
            if (!TryResolveOpenedScene(requested, out scene))
            {
                return SimpleUnityMcpResponse.CreateError(request.requestId, "not_found", $"Open scene not found: {requested}");
            }
        }

        if (!scene.IsValid())
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "not_found", "Scene is invalid.");
        }

        GameObject[] roots = scene.GetRootGameObjects();
        string[] rootPaths = new string[roots.Length];
        for (int i = 0; i < roots.Length; i++)
        {
            rootPaths[i] = BuildGameObjectPath(roots[i]);
        }

        SceneGetData data = new SceneGetData
        {
            sceneName = scene.name,
            scenePath = scene.path,
            isLoaded = scene.isLoaded,
            isDirty = scene.isDirty,
            rootObjectCount = roots.Length,
            rootObjectPaths = rootPaths
        };

        return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(data));
    }

    private static SimpleUnityMcpResponse HandleSceneSave(SimpleUnityMcpRequest request)
    {
        Scene activeScene = SceneManager.GetActiveScene();
        if (!activeScene.IsValid())
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "Active scene is invalid.");
        }

        bool saved;
        string targetPath = string.IsNullOrWhiteSpace(request.scenePath) ? activeScene.path : request.scenePath.Trim();

        try
        {
            if (string.IsNullOrWhiteSpace(targetPath))
            {
                saved = EditorSceneManager.SaveScene(activeScene);
                targetPath = activeScene.path;
            }
            else
            {
                saved = EditorSceneManager.SaveScene(activeScene, targetPath, false);
            }
        }
        catch (Exception ex)
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "internal_error", $"Failed to save scene: {ex.Message}");
        }

        if (!saved)
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "internal_error", "Unity returned save=false.");
        }

        SceneSaveData data = new SceneSaveData
        {
            saved = true,
            sceneName = activeScene.name,
            scenePath = targetPath
        };

        return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(data));
    }

    private static SimpleUnityMcpResponse HandleSceneListOpened(SimpleUnityMcpRequest request)
    {
        int sceneCount = SceneManager.sceneCount;
        Scene activeScene = SceneManager.GetActiveScene();
        List<OpenedSceneEntryData> entries = new List<OpenedSceneEntryData>(sceneCount);
        for (int i = 0; i < sceneCount; i++)
        {
            Scene scene = SceneManager.GetSceneAt(i);
            entries.Add(new OpenedSceneEntryData
            {
                sceneName = scene.name,
                scenePath = scene.path,
                isLoaded = scene.isLoaded,
                isDirty = scene.isDirty,
                isActive = activeScene == scene
            });
        }

        SceneListOpenedData data = new SceneListOpenedData
        {
            openedSceneCount = sceneCount,
            activeSceneName = activeScene.name,
            activeScenePath = activeScene.path,
            scenes = entries.ToArray()
        };

        return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(data));
    }

    private static SimpleUnityMcpResponse HandleSceneSetActive(SimpleUnityMcpRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.scenePath))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "scenePath is required.");
        }

        string requestedPath = request.scenePath.Trim();
        if (!TryResolveOpenedScene(requestedPath, out Scene scene))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "not_found", $"Open scene not found: {requestedPath}");
        }

        Scene activeScene = SceneManager.GetActiveScene();
        bool setActive =
            (activeScene.IsValid() &&
             activeScene.handle == scene.handle) ||
            SceneManager.SetActiveScene(scene);
        if (!setActive)
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "internal_error", $"Failed to set active scene: {requestedPath}");
        }

        SceneSetActiveData data = new SceneSetActiveData
        {
            setActive = true,
            sceneName = scene.name,
            scenePath = scene.path,
            openedSceneCount = SceneManager.sceneCount
        };

        return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(data));
    }

    private static SimpleUnityMcpResponse HandleSceneUnload(SimpleUnityMcpRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.scenePath))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "scenePath is required.");
        }

        string requestedPath = request.scenePath.Trim();
        if (!TryResolveOpenedScene(requestedPath, out Scene scene))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "not_found", $"Open scene not found: {requestedPath}");
        }

        if (SceneManager.sceneCount <= 1)
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "Cannot unload the last open scene.");
        }

        Scene activeScene = SceneManager.GetActiveScene();
        if (activeScene == scene)
        {
            Scene fallback = default;
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                Scene candidate = SceneManager.GetSceneAt(i);
                if (candidate != scene)
                {
                    fallback = candidate;
                    break;
                }
            }

            if (!fallback.IsValid() || !SceneManager.SetActiveScene(fallback))
            {
                return SimpleUnityMcpResponse.CreateError(request.requestId, "internal_error", "Failed to switch active scene before unloading.");
            }
        }

        bool unloaded;
        try
        {
            unloaded = EditorSceneManager.CloseScene(scene, true);
        }
        catch (Exception ex)
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "internal_error", $"Failed to unload scene '{requestedPath}': {ex.Message}");
        }

        if (!unloaded)
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "internal_error", $"Unity returned unload=false for scene '{requestedPath}'.");
        }

        SceneUnloadData data = new SceneUnloadData
        {
            unloaded = true,
            sceneName = scene.name,
            scenePath = scene.path,
            openedSceneCount = SceneManager.sceneCount
        };

        return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(data));
    }

    private static SimpleUnityMcpResponse HandlePlayState(SimpleUnityMcpRequest request)
    {
        PlayStateData data = new PlayStateData
        {
            isPlaying = EditorApplication.isPlaying,
            isPaused = EditorApplication.isPaused,
            isCompiling = EditorApplication.isCompiling,
            isUpdating = EditorApplication.isUpdating,
            willChangePlaymode = EditorApplication.isPlayingOrWillChangePlaymode
        };

        return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(data));
    }

    private static SimpleUnityMcpResponse HandlePlayStart(SimpleUnityMcpRequest request)
    {
        bool requested = false;
        bool usedPlayModeFramework = false;
        string playModeConfigPath = string.Empty;
        string playModeConfigName = string.Empty;
        try
        {
            if (!TryAutoSaveDirtyOpenScenes(out string autoSaveError))
            {
                return SimpleUnityMcpResponse.CreateError(request.requestId, "dirty_scene", autoSaveError);
            }

            if (!EditorApplication.isPlaying && !EditorApplication.isPlayingOrWillChangePlaymode)
            {
                if (string.IsNullOrWhiteSpace(request.playModeConfig))
                {
                    EditorApplication.isPlaying = true;
                }
                else if (!TryStartPlayModeConfiguration(
                             request.playModeConfig,
                             out playModeConfigPath,
                             out playModeConfigName,
                             out string configurationError))
                {
                    return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", configurationError);
                }
                else
                {
                    usedPlayModeFramework = true;
                }

                requested = true;
            }
        }
        catch (Exception ex)
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "internal_error", $"Failed to start play mode: {ex.Message}");
        }

        PlayActionData data = new PlayActionData
        {
            action = "start",
            requested = requested,
            isPlaying = EditorApplication.isPlaying,
            isPaused = EditorApplication.isPaused,
            willChangePlaymode = EditorApplication.isPlayingOrWillChangePlaymode,
            usedPlayModeFramework = usedPlayModeFramework,
            playModeConfigPath = playModeConfigPath,
            playModeConfigName = playModeConfigName
        };

        return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(data));
    }

    private static bool TryAutoSaveDirtyOpenScenes(out string error)
    {
        error = string.Empty;

        List<string> untitledDirtyScenes = null;
        bool hasDirtySceneWithPath = false;

        int sceneCount = SceneManager.sceneCount;
        for (int i = 0; i < sceneCount; i++)
        {
            Scene scene = SceneManager.GetSceneAt(i);
            if (!scene.IsValid() || !scene.isLoaded || !scene.isDirty)
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(scene.path))
            {
                untitledDirtyScenes ??= new List<string>();
                string sceneName = string.IsNullOrWhiteSpace(scene.name) ? $"UntitledScene#{i}" : scene.name;
                untitledDirtyScenes.Add(sceneName);
                continue;
            }

            hasDirtySceneWithPath = true;
        }

        if (untitledDirtyScenes != null && untitledDirtyScenes.Count > 0)
        {
            error =
                "Open untitled scenes have unsaved changes and cannot be auto-saved without user input: " +
                string.Join(", ", untitledDirtyScenes) +
                ". Save or close them, then retry.";
            return false;
        }

        if (hasDirtySceneWithPath && !EditorSceneManager.SaveOpenScenes())
        {
            error = "Failed to auto-save dirty open scenes.";
            return false;
        }

        return true;
    }

    private static SimpleUnityMcpResponse HandlePlayStop(SimpleUnityMcpRequest request)
    {
        bool requested = false;
        bool usedPlayModeFramework = false;
        try
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode)
            {
                if (!TryStopPlayModeConfiguration(out usedPlayModeFramework, out string configurationError))
                {
                    return SimpleUnityMcpResponse.CreateError(request.requestId, "internal_error", configurationError);
                }

                if (!usedPlayModeFramework)
                {
                    EditorApplication.isPlaying = false;
                }

                requested = true;
            }
        }
        catch (Exception ex)
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "internal_error", $"Failed to stop play mode: {ex.Message}");
        }

        PlayActionData data = new PlayActionData
        {
            action = "stop",
            requested = requested,
            isPlaying = EditorApplication.isPlaying,
            isPaused = EditorApplication.isPaused,
            willChangePlaymode = EditorApplication.isPlayingOrWillChangePlaymode,
            usedPlayModeFramework = usedPlayModeFramework
        };

        return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(data));
    }

    private static SimpleUnityMcpResponse HandleSceneHierarchy(SimpleUnityMcpRequest request)
    {
        Scene activeScene = SceneManager.GetActiveScene();
        if (!activeScene.IsValid())
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "Active scene is invalid.");
        }

        bool includeInactive = request.includeInactive;
        int cursor = Mathf.Max(0, request.cursor);
        int pageSize = Mathf.Clamp(
            request.pageSize > 0 ? request.pageSize : (request.maxCount > 0 ? request.maxCount : 200),
            1,
            2000);
        int endExclusive = cursor + pageSize;

        List<HierarchyEntryData> entries = new List<HierarchyEntryData>(Mathf.Min(pageSize, 512));
        int matchIndex = 0;
        bool hasMore = false;
        TraverseSceneObjects(activeScene, includeInactive, (go, path) =>
        {
            if (matchIndex >= endExclusive)
            {
                hasMore = true;
                return false;
            }

            if (matchIndex >= cursor)
            {
                entries.Add(new HierarchyEntryData
                {
                    path = path,
                    name = go.name,
                    activeSelf = go.activeSelf,
                    activeInHierarchy = go.activeInHierarchy,
                    tag = go.tag,
                    layer = go.layer,
                    childCount = go.transform.childCount
                });
            }

            matchIndex++;
            return true;
        });

        SceneHierarchyData data = new SceneHierarchyData
        {
            sceneName = activeScene.name,
            scenePath = activeScene.path,
            returnedCount = entries.Count,
            totalScanned = hasMore ? -1 : matchIndex,
            cursor = cursor,
            pageSize = pageSize,
            nextCursor = hasMore ? endExclusive.ToString(CultureInfo.InvariantCulture) : string.Empty,
            truncated = hasMore,
            entries = entries.ToArray()
        };

        return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(data));
    }

    private static SimpleUnityMcpResponse HandleFindGameObjects(SimpleUnityMcpRequest request)
    {
        Scene activeScene = SceneManager.GetActiveScene();
        if (!activeScene.IsValid())
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "Active scene is invalid.");
        }

        if (string.IsNullOrWhiteSpace(request.searchTerm))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "searchTerm is required.");
        }

        string searchTerm = request.searchTerm.Trim();
        string searchMethod = string.IsNullOrWhiteSpace(request.searchMethod) ? "name" : request.searchMethod.Trim().ToLowerInvariant();
        bool includeInactive = request.includeInactive;
        Type componentType = null;
        if (searchMethod == "component")
        {
            componentType = ResolveComponentType(searchTerm);
            if (componentType == null)
            {
                return SimpleUnityMcpResponse.CreateError(request.requestId, "not_found", $"Component type '{searchTerm}' not found.");
            }
        }

        int cursor = Mathf.Max(0, request.cursor);
        int pageSize = Mathf.Clamp(
            request.pageSize > 0 ? request.pageSize : (request.maxCount > 0 ? request.maxCount : 200),
            1,
            2000);
        int endExclusive = cursor + pageSize;

        List<string> matches = new List<string>(Mathf.Min(pageSize, 256));
        bool hasMore = false;
        int matchIndex = 0;
        TraverseSceneObjects(activeScene, includeInactive, (go, path) =>
        {
            if (!MatchesSearch(go, path, searchMethod, searchTerm, componentType))
            {
                return true;
            }

            if (matchIndex >= endExclusive)
            {
                hasMore = true;
                return false;
            }

            if (matchIndex >= cursor)
            {
                matches.Add(path);
            }

            matchIndex++;
            return true;
        });

        FindGameObjectsData data = new FindGameObjectsData
        {
            searchTerm = searchTerm,
            searchMethod = searchMethod,
            returnedCount = matches.Count,
            totalMatches = hasMore ? -1 : matchIndex,
            cursor = cursor,
            pageSize = pageSize,
            nextCursor = hasMore ? endExclusive.ToString(CultureInfo.InvariantCulture) : string.Empty,
            truncated = hasMore,
            paths = matches.ToArray()
        };

        return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(data));
    }

    private static SimpleUnityMcpResponse HandleGetGameObject(SimpleUnityMcpRequest request)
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

        GameObjectInfoData data = BuildGameObjectInfoData(target);
        return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(data));
    }

    private static SimpleUnityMcpResponse HandleComponentGet(SimpleUnityMcpRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.targetPath))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "targetPath is required.");
        }

        if (string.IsNullOrWhiteSpace(request.componentType))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "componentType is required.");
        }

        GameObject target = ResolveGameObjectByPath(request.targetPath.Trim(), request.includeInactive);
        if (target == null)
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "not_found", $"GameObject not found: {request.targetPath}");
        }

        Type componentType = ResolveComponentType(request.componentType.Trim());
        if (componentType == null)
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "not_found", $"Component type not found: {request.componentType}");
        }

        Component component = target.GetComponent(componentType);
        if (component == null)
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "not_found", $"Component '{componentType.Name}' not found on '{request.targetPath}'.");
        }

        SerializedPropertySnapshotData[] properties = BuildSerializedProperties(component);
        ComponentGetData data = new ComponentGetData
        {
            targetPath = BuildGameObjectPath(target),
            componentType = component.GetType().Name,
            missingScript = false,
            propertyCount = properties.Length,
            properties = properties
        };

        return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(data));
    }

    private static SimpleUnityMcpResponse HandleComponentList(SimpleUnityMcpRequest request)
    {
        string searchTerm = string.IsNullOrWhiteSpace(request.searchTerm) ? string.Empty : request.searchTerm.Trim();
        int maxCount = Mathf.Clamp(
            request.pageSize > 0 ? request.pageSize : (request.maxCount > 0 ? request.maxCount : 300),
            1,
            5000);

        List<ComponentTypeEntryData> entries = new List<ComponentTypeEntryData>(Mathf.Min(512, maxCount));
        HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool truncated = false;

        System.Reflection.Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
        for (int i = 0; i < assemblies.Length; i++)
        {
            Type[] types;
            try
            {
                types = assemblies[i].GetTypes();
            }
            catch (ReflectionTypeLoadException ex)
            {
                types = ex.Types;
            }
            catch
            {
                continue;
            }

            if (types == null)
            {
                continue;
            }

            for (int t = 0; t < types.Length; t++)
            {
                Type type = types[t];
                if (!IsComponentType(type))
                {
                    continue;
                }

                string fullName = type.FullName ?? string.Empty;
                if (!string.IsNullOrEmpty(searchTerm))
                {
                    bool matches = type.Name.IndexOf(searchTerm, StringComparison.OrdinalIgnoreCase) >= 0 ||
                                   fullName.IndexOf(searchTerm, StringComparison.OrdinalIgnoreCase) >= 0;
                    if (!matches)
                    {
                        continue;
                    }
                }

                string key = string.IsNullOrWhiteSpace(fullName) ? type.Name : fullName;
                if (!seen.Add(key))
                {
                    continue;
                }

                if (entries.Count >= maxCount)
                {
                    truncated = true;
                    break;
                }

                entries.Add(new ComponentTypeEntryData
                {
                    name = type.Name ?? string.Empty,
                    fullName = fullName,
                    assembly = type.Assembly.GetName().Name
                });
            }

            if (truncated)
            {
                break;
            }
        }

        entries.Sort((a, b) =>
        {
            int nameCompare = string.Compare(a.name, b.name, StringComparison.OrdinalIgnoreCase);
            if (nameCompare != 0)
            {
                return nameCompare;
            }

            return string.Compare(a.fullName, b.fullName, StringComparison.OrdinalIgnoreCase);
        });

        ComponentListData data = new ComponentListData
        {
            searchTerm = searchTerm,
            returnedCount = entries.Count,
            truncated = truncated,
            entries = entries.ToArray()
        };

        return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(data));
    }

    private static SimpleUnityMcpResponse HandleListGameObjects(SimpleUnityMcpRequest request)
    {
        Scene activeScene = SceneManager.GetActiveScene();
        if (!activeScene.IsValid())
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "Active scene is invalid.");
        }

        bool includeInactive = request.includeInactive;
        int cursor = Mathf.Max(0, request.cursor);
        int pageSize = Mathf.Clamp(
            request.pageSize > 0 ? request.pageSize : (request.maxCount > 0 ? request.maxCount : 200),
            1,
            2000);
        int endExclusive = cursor + pageSize;
        bool detailed = string.Equals((request.mode ?? string.Empty).Trim(), "detailed", StringComparison.OrdinalIgnoreCase);
        string searchTerm = string.IsNullOrWhiteSpace(request.searchTerm) ? string.Empty : request.searchTerm.Trim();

        List<string> paths = new List<string>(Mathf.Min(pageSize, 512));
        List<GameObjectInfoData> entries = detailed ? new List<GameObjectInfoData>(Mathf.Min(pageSize, 128)) : null;
        bool hasMore = false;
        int matchIndex = 0;
        TraverseSceneObjects(activeScene, includeInactive, (go, path) =>
        {
            if (!string.IsNullOrEmpty(searchTerm))
            {
                bool matches = go.name.IndexOf(searchTerm, StringComparison.OrdinalIgnoreCase) >= 0 ||
                    path.IndexOf(searchTerm, StringComparison.OrdinalIgnoreCase) >= 0;
                if (!matches)
                {
                    return true;
                }
            }

            if (matchIndex >= endExclusive)
            {
                hasMore = true;
                return false;
            }

            if (matchIndex >= cursor)
            {
                paths.Add(path);
                if (detailed)
                {
                    entries.Add(BuildGameObjectInfoData(go));
                }
            }

            matchIndex++;
            return true;
        });

        ListGameObjectsData data = new ListGameObjectsData
        {
            mode = detailed ? "detailed" : "paths",
            searchTerm = searchTerm,
            cursor = cursor,
            pageSize = pageSize,
            nextCursor = hasMore ? endExclusive.ToString(CultureInfo.InvariantCulture) : string.Empty,
            returnedCount = paths.Count,
            totalMatches = hasMore ? -1 : matchIndex,
            truncated = hasMore,
            paths = paths.ToArray(),
            entries = detailed ? entries.ToArray() : new GameObjectInfoData[0]
        };

        return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(data));
    }

    private static SimpleUnityMcpResponse HandleGameObjectDuplicate(SimpleUnityMcpRequest request)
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

        GameObject duplicate;
        try
        {
            if (source.transform.parent != null)
            {
                duplicate = UnityEngine.Object.Instantiate(source, source.transform.parent);
            }
            else
            {
                duplicate = UnityEngine.Object.Instantiate(source);
            }
        }
        catch (Exception ex)
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "internal_error", $"Failed to duplicate GameObject: {ex.Message}");
        }

        if (!string.IsNullOrWhiteSpace(request.name))
        {
            duplicate.name = request.name.Trim();
        }

        if (!string.IsNullOrWhiteSpace(request.parentPath))
        {
            GameObject parent = ResolveGameObjectByPath(request.parentPath.Trim(), includeInactive: true);
            if (parent == null)
            {
                UnityEngine.Object.DestroyImmediate(duplicate);
                return SimpleUnityMcpResponse.CreateError(request.requestId, "not_found", $"Parent GameObject not found: {request.parentPath}");
            }

            duplicate.transform.SetParent(parent.transform, request.worldSpace);
        }

        EditorSceneManager.MarkSceneDirty(source.scene);
        DuplicateGameObjectData data = new DuplicateGameObjectData
        {
            duplicated = true,
            sourcePath = BuildGameObjectPath(source),
            duplicatePath = BuildGameObjectPath(duplicate),
            parentPath = duplicate.transform.parent == null ? string.Empty : BuildGameObjectPath(duplicate.transform.parent.gameObject),
            name = duplicate.name
        };

        return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(data));
    }

    private static SimpleUnityMcpResponse HandleAssetsFind(SimpleUnityMcpRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.searchTerm))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "searchTerm is required.");
        }

        string searchTerm = request.searchTerm.Trim();
        int maxCount = Mathf.Clamp(
            request.pageSize > 0 ? request.pageSize : (request.maxCount > 0 ? request.maxCount : 200),
            1,
            5000);
        bool includePackages = request.includePackages;

        string[] guids = AssetDatabase.FindAssets(searchTerm);
        List<string> assetPaths = new List<string>(Mathf.Min(maxCount, guids.Length));
        for (int i = 0; i < guids.Length; i++)
        {
            string path = AssetDatabase.GUIDToAssetPath(guids[i]);
            if (string.IsNullOrWhiteSpace(path))
            {
                continue;
            }

            if (!includePackages && path.StartsWith("Packages/", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            assetPaths.Add(path.Replace('\\', '/'));
        }

        assetPaths.Sort(StringComparer.OrdinalIgnoreCase);
        int totalFound = assetPaths.Count;
        bool truncated = assetPaths.Count > maxCount;
        if (truncated)
        {
            assetPaths.RemoveRange(maxCount, assetPaths.Count - maxCount);
        }

        AssetsFindData data = new AssetsFindData
        {
            searchTerm = searchTerm,
            includePackages = includePackages,
            returnedCount = assetPaths.Count,
            totalFound = totalFound,
            truncated = truncated,
            assetPaths = assetPaths.ToArray()
        };

        return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(data));
    }

    private static SimpleUnityMcpResponse HandleAssetsGetData(SimpleUnityMcpRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.assetPath))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "assetPath is required.");
        }

        string assetPath = NormalizeAssetPath(request.assetPath);
        bool exists = AssetPathExists(assetPath);
        if (!exists)
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "not_found", $"Asset not found: {assetPath}");
        }

        bool isFolder = AssetDatabase.IsValidFolder(assetPath);
        string guid = AssetDatabase.AssetPathToGUID(assetPath) ?? string.Empty;
        Type type = AssetDatabase.GetMainAssetTypeAtPath(assetPath);
        string assetType = type == null ? string.Empty : type.FullName;

        string absolutePath = Path.Combine(Directory.GetCurrentDirectory(), assetPath.Replace('/', Path.DirectorySeparatorChar));
        long fileSizeBytes = 0;
        string lastWriteUtc = string.Empty;
        try
        {
            if (File.Exists(absolutePath))
            {
                FileInfo info = new FileInfo(absolutePath);
                fileSizeBytes = info.Length;
                lastWriteUtc = info.LastWriteTimeUtc.ToString("o");
            }
        }
        catch
        {
            fileSizeBytes = 0;
            lastWriteUtc = string.Empty;
        }

        string[] dependencies = new string[0];
        if (request.includeDependencies)
        {
            string[] resolved = AssetDatabase.GetDependencies(new[] { assetPath }, recursive: true);
            List<string> filtered = new List<string>(resolved.Length);
            for (int i = 0; i < resolved.Length; i++)
            {
                string candidate = NormalizeAssetPath(resolved[i]);
                if (string.Equals(candidate, assetPath, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                filtered.Add(candidate);
            }

            filtered.Sort(StringComparer.OrdinalIgnoreCase);
            dependencies = filtered.ToArray();
        }

        AssetDataInfo data = new AssetDataInfo
        {
            assetPath = assetPath,
            exists = true,
            isFolder = isFolder,
            guid = guid,
            assetType = assetType,
            fileSizeBytes = fileSizeBytes,
            lastWriteUtc = lastWriteUtc,
            includeDependencies = request.includeDependencies,
            dependencyCount = dependencies.Length,
            dependencies = dependencies
        };

        return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(data));
    }

    private static SimpleUnityMcpResponse HandleAssetsCreate(SimpleUnityMcpRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.assetPath))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "assetPath is required.");
        }

        string assetPath = NormalizeAssetPath(request.assetPath);
        if (!IsAssetsWritablePath(assetPath))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "assetPath must be under Assets/.");
        }

        if (assetPath.EndsWith("/", StringComparison.Ordinal))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "assetPath must point to a file, not a folder.");
        }

        bool exists = AssetPathExists(assetPath);
        if (exists && !request.overwrite)
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "conflict", $"Asset already exists: {assetPath}");
        }

        string absolutePath = Path.Combine(Directory.GetCurrentDirectory(), assetPath.Replace('/', Path.DirectorySeparatorChar));
        try
        {
            string directory = Path.GetDirectoryName(absolutePath);
            if (!string.IsNullOrWhiteSpace(directory) && !Directory.Exists(directory))
            {
                Directory.CreateDirectory(directory);
            }

            string content = request.content ?? string.Empty;
            File.WriteAllText(absolutePath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            AssetDatabase.ImportAsset(assetPath, ImportAssetOptions.ForceSynchronousImport);
        }
        catch (Exception ex)
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "internal_error", $"Failed to create asset '{assetPath}': {ex.Message}");
        }

        string guid = AssetDatabase.AssetPathToGUID(assetPath) ?? string.Empty;
        Type assetType = AssetDatabase.GetMainAssetTypeAtPath(assetPath);
        long fileSizeBytes = 0;
        try
        {
            if (File.Exists(absolutePath))
            {
                fileSizeBytes = new FileInfo(absolutePath).Length;
            }
        }
        catch
        {
            fileSizeBytes = 0;
        }

        AssetsCreateData data = new AssetsCreateData
        {
            created = true,
            assetPath = assetPath,
            guid = guid,
            assetType = assetType == null ? string.Empty : assetType.FullName,
            fileSizeBytes = fileSizeBytes
        };

        return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(data));
    }

    private static SimpleUnityMcpResponse HandleAssetsMaterialCreate(SimpleUnityMcpRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.outputPath))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "outputPath is required.");
        }

        string materialPath = NormalizeAssetPath(request.outputPath);
        if (!materialPath.EndsWith(".mat", StringComparison.OrdinalIgnoreCase))
        {
            materialPath += ".mat";
        }

        if (!IsAssetsWritablePath(materialPath))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "outputPath must be under Assets/.");
        }

        if (AssetPathExists(materialPath))
        {
            if (!request.overwrite)
            {
                return SimpleUnityMcpResponse.CreateError(request.requestId, "conflict", $"Asset already exists: {materialPath}");
            }

            if (!AssetDatabase.DeleteAsset(materialPath))
            {
                return SimpleUnityMcpResponse.CreateError(request.requestId, "internal_error", $"Failed to overwrite existing material: {materialPath}");
            }
        }

        string shaderName = string.IsNullOrWhiteSpace(request.shaderName) ? "Standard" : request.shaderName.Trim();
        Shader shader = Shader.Find(shaderName);
        if (shader == null)
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "not_found", $"Shader not found: {shaderName}");
        }

        try
        {
            string absolutePath = Path.Combine(Directory.GetCurrentDirectory(), materialPath.Replace('/', Path.DirectorySeparatorChar));
            string directory = Path.GetDirectoryName(absolutePath);
            if (!string.IsNullOrWhiteSpace(directory) && !Directory.Exists(directory))
            {
                Directory.CreateDirectory(directory);
            }

            Material material = new Material(shader);
            AssetDatabase.CreateAsset(material, materialPath);
            AssetDatabase.ImportAsset(materialPath, ImportAssetOptions.ForceSynchronousImport);
        }
        catch (Exception ex)
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "internal_error", $"Failed to create material '{materialPath}': {ex.Message}");
        }

        AssetsMaterialCreateData data = new AssetsMaterialCreateData
        {
            created = true,
            materialPath = materialPath,
            guid = AssetDatabase.AssetPathToGUID(materialPath) ?? string.Empty,
            shaderName = shaderName
        };

        return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(data));
    }

    private static SimpleUnityMcpResponse HandleAssetsShaderListAll(SimpleUnityMcpRequest request)
    {
        string searchTerm = string.IsNullOrWhiteSpace(request.searchTerm) ? string.Empty : request.searchTerm.Trim();
        int maxCount = Mathf.Clamp(
            request.pageSize > 0 ? request.pageSize : (request.maxCount > 0 ? request.maxCount : 2000),
            1,
            20000);

        HashSet<string> names = new HashSet<string>(StringComparer.Ordinal);
        string[] shaderGuids = AssetDatabase.FindAssets("t:Shader");
        for (int i = 0; i < shaderGuids.Length; i++)
        {
            string path = AssetDatabase.GUIDToAssetPath(shaderGuids[i]);
            Shader shader = AssetDatabase.LoadAssetAtPath<Shader>(path);
            if (shader != null && !string.IsNullOrWhiteSpace(shader.name))
            {
                names.Add(shader.name);
            }
        }

        Shader[] loadedShaders = Resources.FindObjectsOfTypeAll<Shader>();
        for (int i = 0; i < loadedShaders.Length; i++)
        {
            Shader shader = loadedShaders[i];
            if (shader != null && !string.IsNullOrWhiteSpace(shader.name))
            {
                names.Add(shader.name);
            }
        }

        List<string> filtered = new List<string>(names.Count);
        foreach (string shaderName in names)
        {
            if (!string.IsNullOrWhiteSpace(searchTerm) &&
                shaderName.IndexOf(searchTerm, StringComparison.OrdinalIgnoreCase) < 0)
            {
                continue;
            }

            filtered.Add(shaderName);
        }

        filtered.Sort(StringComparer.OrdinalIgnoreCase);
        int totalFound = filtered.Count;
        bool truncated = filtered.Count > maxCount;
        if (truncated)
        {
            filtered.RemoveRange(maxCount, filtered.Count - maxCount);
        }

        AssetsShaderListData data = new AssetsShaderListData
        {
            searchTerm = searchTerm,
            returnedCount = filtered.Count,
            totalFound = totalFound,
            truncated = truncated,
            shaderNames = filtered.ToArray()
        };

        return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(data));
    }

    private static SimpleUnityMcpResponse HandleAssetsCreateFolder(SimpleUnityMcpRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.parentPath))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "parentPath is required.");
        }

        if (string.IsNullOrWhiteSpace(request.name))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "name is required.");
        }

        string parentPath = NormalizeAssetPath(request.parentPath);
        string name = request.name.Trim();
        if (!IsAssetsWritablePath(parentPath))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "parentPath must be under Assets/.");
        }

        if (!AssetDatabase.IsValidFolder(parentPath))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "not_found", $"Parent folder not found: {parentPath}");
        }

        string folderPath = NormalizeAssetPath($"{parentPath}/{name}");
        if (AssetPathExists(folderPath))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "conflict", $"Asset already exists: {folderPath}");
        }

        string guid = AssetDatabase.CreateFolder(parentPath, name);
        if (string.IsNullOrWhiteSpace(guid))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "internal_error", $"Failed to create folder '{name}' under '{parentPath}'.");
        }

        AssetsCreateFolderData data = new AssetsCreateFolderData
        {
            created = true,
            parentPath = parentPath,
            name = name,
            folderPath = folderPath,
            guid = guid
        };

        return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(data));
    }

    private static SimpleUnityMcpResponse HandleAssetsCopy(SimpleUnityMcpRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.assetPath) || string.IsNullOrWhiteSpace(request.outputPath))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "assetPath and outputPath are required.");
        }

        string sourcePath = NormalizeAssetPath(request.assetPath);
        string destinationPath = NormalizeAssetPath(request.outputPath);
        if (!IsAssetsWritablePath(sourcePath) || !IsAssetsWritablePath(destinationPath))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "assetPath and outputPath must be under Assets/.");
        }

        if (!AssetPathExists(sourcePath))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "not_found", $"Asset not found: {sourcePath}");
        }

        if (AssetPathExists(destinationPath))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "conflict", $"Destination already exists: {destinationPath}");
        }

        bool copied = AssetDatabase.CopyAsset(sourcePath, destinationPath);
        if (!copied)
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "internal_error", $"Asset copy failed: '{sourcePath}' -> '{destinationPath}'.");
        }

        AssetsCopyData data = new AssetsCopyData
        {
            copied = true,
            sourcePath = sourcePath,
            destinationPath = destinationPath
        };

        return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(data));
    }

    private static SimpleUnityMcpResponse HandleAssetsMove(SimpleUnityMcpRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.assetPath) || string.IsNullOrWhiteSpace(request.outputPath))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "assetPath and outputPath are required.");
        }

        string sourcePath = NormalizeAssetPath(request.assetPath);
        string destinationPath = NormalizeAssetPath(request.outputPath);
        if (!IsAssetsWritablePath(sourcePath) || !IsAssetsWritablePath(destinationPath))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "assetPath and outputPath must be under Assets/.");
        }

        if (!AssetPathExists(sourcePath))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "not_found", $"Asset not found: {sourcePath}");
        }

        if (AssetPathExists(destinationPath))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "conflict", $"Destination already exists: {destinationPath}");
        }

        string moveError = AssetDatabase.MoveAsset(sourcePath, destinationPath);
        if (!string.IsNullOrWhiteSpace(moveError))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "internal_error", $"Asset move failed: {moveError}");
        }

        AssetsMoveData data = new AssetsMoveData
        {
            moved = true,
            sourcePath = sourcePath,
            destinationPath = destinationPath
        };

        return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(data));
    }

    private static SimpleUnityMcpResponse HandleAssetsDelete(SimpleUnityMcpRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.assetPath))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "assetPath is required.");
        }

        string assetPath = NormalizeAssetPath(request.assetPath);
        if (!IsAssetsWritablePath(assetPath))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "assetPath must be under Assets/.");
        }

        if (!AssetPathExists(assetPath))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "not_found", $"Asset not found: {assetPath}");
        }

        bool deleted = AssetDatabase.DeleteAsset(assetPath);
        if (!deleted)
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "internal_error", $"Failed to delete asset: {assetPath}");
        }

        AssetsDeleteData data = new AssetsDeleteData
        {
            deleted = true,
            assetPath = assetPath
        };

        return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(data));
    }

    private static SimpleUnityMcpResponse HandleEditorSelectionGet(SimpleUnityMcpRequest request)
    {
        EditorSelectionData data = BuildEditorSelectionData(Selection.objects);
        return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(data));
    }

    private static SimpleUnityMcpResponse HandleEditorSelectionSet(SimpleUnityMcpRequest request)
    {
        HashSet<string> requestedEntries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(request.targetPath))
        {
            requestedEntries.Add(request.targetPath.Trim());
        }

        string[] extraPaths = ParseCsvList(request.pathsCsv);
        for (int i = 0; i < extraPaths.Length; i++)
        {
            requestedEntries.Add(extraPaths[i]);
        }

        if (requestedEntries.Count == 0)
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "targetPath or pathsCsv is required.");
        }

        List<UnityEngine.Object> resolved = new List<UnityEngine.Object>(requestedEntries.Count);
        List<string> missing = new List<string>();
        foreach (string entry in requestedEntries)
        {
            string normalized = NormalizeAssetPath(entry);
            UnityEngine.Object resolvedObject = null;
            if (normalized.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase) ||
                normalized.StartsWith("Packages/", StringComparison.OrdinalIgnoreCase))
            {
                resolvedObject = AssetDatabase.LoadMainAssetAtPath(normalized);
            }

            if (resolvedObject == null)
            {
                resolvedObject = ResolveGameObjectByPath(entry, includeInactive: true);
            }

            if (resolvedObject == null)
            {
                missing.Add(entry);
                continue;
            }

            resolved.Add(resolvedObject);
        }

        if (resolved.Count == 0)
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "not_found", "No requested selection targets were resolved.");
        }

        Selection.objects = resolved.ToArray();
        Selection.activeObject = resolved[0];

        EditorSelectionSetData data = new EditorSelectionSetData
        {
            updated = true,
            requestedCount = requestedEntries.Count,
            resolvedCount = resolved.Count,
            missingCount = missing.Count,
            missingEntries = missing.ToArray(),
            selection = BuildEditorSelectionData(Selection.objects)
        };

        return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(data));
    }

    private static SimpleUnityMcpResponse HandleSetTransform(SimpleUnityMcpRequest request)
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

        Transform transform = target.transform;
        bool useWorld = request.worldSpace;

        Vector3 parsedPosition = Vector3.zero;
        if (!string.IsNullOrWhiteSpace(request.position) && !TryParseVector3(request.position, out parsedPosition))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "Invalid position format. Expected 'x,y,z'.");
        }
        else if (!string.IsNullOrWhiteSpace(request.position))
        {
            if (useWorld)
            {
                transform.position = parsedPosition;
            }
            else
            {
                transform.localPosition = parsedPosition;
            }
        }

        Vector3 parsedRotation = Vector3.zero;
        if (!string.IsNullOrWhiteSpace(request.rotation) && !TryParseVector3(request.rotation, out parsedRotation))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "Invalid rotation format. Expected 'x,y,z'.");
        }
        else if (!string.IsNullOrWhiteSpace(request.rotation))
        {
            if (useWorld)
            {
                transform.eulerAngles = parsedRotation;
            }
            else
            {
                transform.localEulerAngles = parsedRotation;
            }
        }

        Vector3 parsedScale = Vector3.one;
        if (!string.IsNullOrWhiteSpace(request.scale) && !TryParseVector3(request.scale, out parsedScale))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "Invalid scale format. Expected 'x,y,z'.");
        }
        else if (!string.IsNullOrWhiteSpace(request.scale))
        {
            transform.localScale = parsedScale;
        }

        EditorUtility.SetDirty(target);

        SetTransformData data = new SetTransformData
        {
            targetPath = request.targetPath.Trim(),
            worldSpace = useWorld,
            position = ToVector3Data(transform.position),
            localPosition = ToVector3Data(transform.localPosition),
            rotationEuler = ToVector3Data(transform.eulerAngles),
            localRotationEuler = ToVector3Data(transform.localEulerAngles),
            localScale = ToVector3Data(transform.localScale)
        };

        return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(data));
    }

    private static SimpleUnityMcpResponse HandleCreateGameObject(SimpleUnityMcpRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.name))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "name is required.");
        }

        Scene activeScene = SceneManager.GetActiveScene();
        if (!activeScene.IsValid())
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "Active scene is invalid.");
        }

        GameObject parent = null;
        if (!string.IsNullOrWhiteSpace(request.parentPath))
        {
            parent = ResolveGameObjectByPath(request.parentPath.Trim(), includeInactive: true);
            if (parent == null)
            {
                return SimpleUnityMcpResponse.CreateError(request.requestId, "not_found", $"Parent GameObject not found: {request.parentPath}");
            }
        }

        GameObject created;
        string primitive = request.primitiveType?.Trim();
        bool isEmptyPrimitive = string.IsNullOrWhiteSpace(primitive) ||
            primitive.Equals("empty", StringComparison.OrdinalIgnoreCase) ||
            primitive.Equals("none", StringComparison.OrdinalIgnoreCase);
        bool isUiEmptyPrimitive = !string.IsNullOrWhiteSpace(primitive) &&
            primitive.Equals("uiempty", StringComparison.OrdinalIgnoreCase);
        if (isEmptyPrimitive || isUiEmptyPrimitive)
        {
            bool createRectTransform = isUiEmptyPrimitive || (parent != null && parent.transform is RectTransform);
            created = createRectTransform
                ? new GameObject(request.name.Trim(), typeof(RectTransform))
                : new GameObject(request.name.Trim());
        }
        else
        {
            if (!TryParsePrimitiveType(primitive, out PrimitiveType primitiveType))
            {
                return SimpleUnityMcpResponse.CreateError(
                    request.requestId,
                    "validation_error",
                    $"Unsupported primitiveType '{request.primitiveType}'. Allowed: Sphere, Capsule, Cylinder, Cube, Plane, Quad, Empty, UIEmpty.");
            }

            created = GameObject.CreatePrimitive(primitiveType);
            created.name = request.name.Trim();
        }

        created.transform.SetParent(parent != null ? parent.transform : null, worldPositionStays: false);

        Vector3 parsedPosition;
        if (!string.IsNullOrWhiteSpace(request.position))
        {
            if (!TryParseVector3(request.position, out parsedPosition))
            {
                UnityEngine.Object.DestroyImmediate(created);
                return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "Invalid position format. Expected 'x,y,z'.");
            }

            if (request.worldSpace)
            {
                created.transform.position = parsedPosition;
            }
            else
            {
                created.transform.localPosition = parsedPosition;
            }
        }

        Vector3 parsedRotation;
        if (!string.IsNullOrWhiteSpace(request.rotation))
        {
            if (!TryParseVector3(request.rotation, out parsedRotation))
            {
                UnityEngine.Object.DestroyImmediate(created);
                return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "Invalid rotation format. Expected 'x,y,z'.");
            }

            if (request.worldSpace)
            {
                created.transform.eulerAngles = parsedRotation;
            }
            else
            {
                created.transform.localEulerAngles = parsedRotation;
            }
        }

        Vector3 parsedScale;
        if (!string.IsNullOrWhiteSpace(request.scale))
        {
            if (!TryParseVector3(request.scale, out parsedScale))
            {
                UnityEngine.Object.DestroyImmediate(created);
                return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "Invalid scale format. Expected 'x,y,z'.");
            }

            created.transform.localScale = parsedScale;
        }

        if (created.scene.IsValid())
        {
            EditorSceneManager.MarkSceneDirty(created.scene);
        }

        CreateGameObjectData data = new CreateGameObjectData
        {
            created = true,
            createdPath = BuildGameObjectPath(created),
            parentPath = parent != null ? BuildGameObjectPath(parent) : string.Empty,
            primitiveType = isUiEmptyPrimitive ? "UIEmpty" : (string.IsNullOrWhiteSpace(primitive) ? "Empty" : primitive),
            worldSpace = request.worldSpace,
            position = ToVector3Data(created.transform.position),
            localPosition = ToVector3Data(created.transform.localPosition),
            rotationEuler = ToVector3Data(created.transform.eulerAngles),
            localRotationEuler = ToVector3Data(created.transform.localEulerAngles),
            localScale = ToVector3Data(created.transform.localScale)
        };

        return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(data));
    }

    private static SimpleUnityMcpResponse HandleInstantiatePrefabInScene(SimpleUnityMcpRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.prefabPath))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "prefabPath is required.");
        }

        string prefabPath = request.prefabPath.Trim();
        GameObject prefabAsset = AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath);
        if (prefabAsset == null)
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "not_found", $"Prefab asset not found: {prefabPath}");
        }

        Scene activeScene = SceneManager.GetActiveScene();
        if (!activeScene.IsValid())
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "Active scene is invalid.");
        }

        GameObject parent = null;
        if (!string.IsNullOrWhiteSpace(request.parentPath))
        {
            parent = ResolveGameObjectByPath(request.parentPath.Trim(), includeInactive: true);
            if (parent == null)
            {
                return SimpleUnityMcpResponse.CreateError(request.requestId, "not_found", $"Parent GameObject not found: {request.parentPath}");
            }
        }

        GameObject instance;
        try
        {
            instance = PrefabUtility.InstantiatePrefab(prefabAsset, activeScene) as GameObject;
        }
        catch (Exception ex)
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "internal_error", $"Failed to instantiate prefab: {ex.Message}");
        }

        if (instance == null)
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "internal_error", $"Failed to instantiate prefab: {prefabPath}");
        }

        if (!string.IsNullOrWhiteSpace(request.name))
        {
            instance.name = request.name.Trim();
        }

        instance.transform.SetParent(parent != null ? parent.transform : null, worldPositionStays: false);

        Vector3 parsedPosition;
        if (!string.IsNullOrWhiteSpace(request.position))
        {
            if (!TryParseVector3(request.position, out parsedPosition))
            {
                UnityEngine.Object.DestroyImmediate(instance);
                return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "Invalid position format. Expected 'x,y,z'.");
            }

            if (request.worldSpace)
            {
                instance.transform.position = parsedPosition;
            }
            else
            {
                instance.transform.localPosition = parsedPosition;
            }
        }

        Vector3 parsedRotation;
        if (!string.IsNullOrWhiteSpace(request.rotation))
        {
            if (!TryParseVector3(request.rotation, out parsedRotation))
            {
                UnityEngine.Object.DestroyImmediate(instance);
                return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "Invalid rotation format. Expected 'x,y,z'.");
            }

            if (request.worldSpace)
            {
                instance.transform.eulerAngles = parsedRotation;
            }
            else
            {
                instance.transform.localEulerAngles = parsedRotation;
            }
        }

        Vector3 parsedScale;
        if (!string.IsNullOrWhiteSpace(request.scale))
        {
            if (!TryParseVector3(request.scale, out parsedScale))
            {
                UnityEngine.Object.DestroyImmediate(instance);
                return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "Invalid scale format. Expected 'x,y,z'.");
            }

            instance.transform.localScale = parsedScale;
        }

        EditorSceneManager.MarkSceneDirty(activeScene);

        InstantiatePrefabInSceneData data = new InstantiatePrefabInSceneData
        {
            instantiated = true,
            prefabPath = prefabPath,
            instancePath = BuildGameObjectPath(instance),
            parentPath = parent != null ? BuildGameObjectPath(parent) : string.Empty,
            worldSpace = request.worldSpace,
            position = ToVector3Data(instance.transform.position),
            localPosition = ToVector3Data(instance.transform.localPosition),
            rotationEuler = ToVector3Data(instance.transform.eulerAngles),
            localRotationEuler = ToVector3Data(instance.transform.localEulerAngles),
            localScale = ToVector3Data(instance.transform.localScale)
        };

        return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(data));
    }

    private static SimpleUnityMcpResponse HandleDeleteGameObject(SimpleUnityMcpRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.targetPath))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "targetPath is required.");
        }

        GameObject target = ResolveGameObjectByPath(request.targetPath.Trim(), includeInactive: true);
        if (target == null)
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "not_found", $"GameObject not found: {request.targetPath}");
        }

        string deletedPath = BuildGameObjectPath(target);
        Scene scene = target.scene;
        UnityEngine.Object.DestroyImmediate(target);
        if (scene.IsValid())
        {
            EditorSceneManager.MarkSceneDirty(scene);
        }

        DeleteGameObjectData data = new DeleteGameObjectData
        {
            deleted = true,
            deletedPath = deletedPath
        };

        return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(data));
    }

    private static SimpleUnityMcpResponse HandleRenameGameObject(SimpleUnityMcpRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.targetPath))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "targetPath is required.");
        }

        if (string.IsNullOrWhiteSpace(request.name))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "name is required.");
        }

        GameObject target = ResolveGameObjectByPath(request.targetPath.Trim(), includeInactive: true);
        if (target == null)
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "not_found", $"GameObject not found: {request.targetPath}");
        }

        string oldPath = BuildGameObjectPath(target);
        target.name = request.name.Trim();
        string newPath = BuildGameObjectPath(target);
        if (target.scene.IsValid())
        {
            EditorSceneManager.MarkSceneDirty(target.scene);
        }

        RenameGameObjectData data = new RenameGameObjectData
        {
            renamed = true,
            oldPath = oldPath,
            newPath = newPath
        };

        return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(data));
    }

    private static SimpleUnityMcpResponse HandleParentGameObject(SimpleUnityMcpRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.targetPath))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "targetPath is required.");
        }

        GameObject child = ResolveGameObjectByPath(request.targetPath.Trim(), includeInactive: true);
        if (child == null)
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "not_found", $"Child GameObject not found: {request.targetPath}");
        }

        GameObject parent = null;
        if (!string.IsNullOrWhiteSpace(request.parentPath))
        {
            parent = ResolveGameObjectByPath(request.parentPath.Trim(), includeInactive: true);
            if (parent == null)
            {
                return SimpleUnityMcpResponse.CreateError(request.requestId, "not_found", $"Parent GameObject not found: {request.parentPath}");
            }
        }

        if (parent == child)
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "Child and parent cannot be the same object.");
        }

        if (parent != null && parent.transform.IsChildOf(child.transform))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "Parent cannot be a descendant of the child.");
        }

        if (!TryEnsureEditableHierarchyMutation(child, parent, out string ensureEditableError))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", ensureEditableError);
        }

        child.transform.SetParent(parent != null ? parent.transform : null, request.worldSpace);
        if (child.scene.IsValid())
        {
            EditorSceneManager.MarkSceneDirty(child.scene);
        }

        ParentGameObjectData data = new ParentGameObjectData
        {
            reparented = true,
            childPath = BuildGameObjectPath(child),
            parentPath = parent != null ? BuildGameObjectPath(parent) : string.Empty,
            worldSpace = request.worldSpace
        };

        return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(data));
    }

    private static SimpleUnityMcpResponse HandleSetLayer(SimpleUnityMcpRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.targetPath))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "targetPath is required.");
        }

        if (string.IsNullOrWhiteSpace(request.layer))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "layer is required.");
        }

        GameObject target = ResolveGameObjectByPath(request.targetPath.Trim(), includeInactive: true);
        if (target == null)
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "not_found", $"GameObject not found: {request.targetPath}");
        }

        if (!TryResolveLayer(request.layer, out int layerIndex, out string layerName, out string error))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", error);
        }

        target.layer = layerIndex;
        if (target.scene.IsValid())
        {
            EditorSceneManager.MarkSceneDirty(target.scene);
        }

        SetLayerData data = new SetLayerData
        {
            updated = true,
            targetPath = BuildGameObjectPath(target),
            layerName = layerName,
            layer = layerIndex
        };

        return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(data));
    }

    private static SimpleUnityMcpResponse HandleTagsLayersList(SimpleUnityMcpRequest request)
    {
        string[] tags = InternalEditorUtility.tags ?? Array.Empty<string>();
        string[] layerNames = InternalEditorUtility.layers ?? Array.Empty<string>();
        List<TagLayerEntryData> layers = new List<TagLayerEntryData>(layerNames.Length);
        for (int i = 0; i < layerNames.Length; i++)
        {
            string layerName = layerNames[i];
            if (string.IsNullOrWhiteSpace(layerName))
            {
                continue;
            }

            int layerIndex = LayerMask.NameToLayer(layerName);
            layers.Add(new TagLayerEntryData
            {
                index = layerIndex,
                name = layerName
            });
        }

        layers.Sort((a, b) => a.index.CompareTo(b.index));

        TagsLayersListData data = new TagsLayersListData
        {
            tagsCount = tags.Length,
            layersCount = layers.Count,
            tags = tags,
            layers = layers.ToArray()
        };

        return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(data));
    }

    private static SimpleUnityMcpResponse HandleSceneValidate(SimpleUnityMcpRequest request)
    {
        Scene scene;
        if (string.IsNullOrWhiteSpace(request.scenePath))
        {
            scene = SceneManager.GetActiveScene();
            if (!scene.IsValid())
            {
                return SimpleUnityMcpResponse.CreateError(request.requestId, "not_found", "Active scene is invalid.");
            }
        }
        else
        {
            string requested = request.scenePath.Trim();
            if (!TryResolveOpenedScene(requested, out scene))
            {
                return SimpleUnityMcpResponse.CreateError(request.requestId, "not_found", $"Open scene not found: {requested}");
            }
        }

        if (!scene.IsValid() || !scene.isLoaded)
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "Scene is not loaded.");
        }

        GameObject[] roots = scene.GetRootGameObjects();
        int gameObjectCount = 0;
        int inactiveObjectCount = 0;
        int missingScriptsCount = 0;
        List<Transform> stack = new List<Transform>(128);
        for (int i = 0; i < roots.Length; i++)
        {
            if (roots[i] != null)
            {
                stack.Add(roots[i].transform);
            }
        }

        while (stack.Count > 0)
        {
            int lastIndex = stack.Count - 1;
            Transform current = stack[lastIndex];
            stack.RemoveAt(lastIndex);
            if (current == null)
            {
                continue;
            }

            GameObject go = current.gameObject;
            gameObjectCount++;
            if (!go.activeInHierarchy)
            {
                inactiveObjectCount++;
            }

            missingScriptsCount += GameObjectUtility.GetMonoBehavioursWithMissingScriptCount(go);
            for (int i = 0; i < current.childCount; i++)
            {
                stack.Add(current.GetChild(i));
            }
        }

        List<string> warnings = new List<string>(4);
        if (roots.Length == 0)
        {
            warnings.Add("Scene has no root objects.");
        }

        if (missingScriptsCount > 0)
        {
            warnings.Add($"Scene contains missing scripts: {missingScriptsCount}.");
        }

        SceneValidateData data = new SceneValidateData
        {
            isValid = missingScriptsCount == 0,
            sceneName = scene.name,
            scenePath = scene.path,
            isLoaded = scene.isLoaded,
            rootObjectCount = roots.Length,
            gameObjectCount = gameObjectCount,
            inactiveObjectCount = inactiveObjectCount,
            missingScriptsCount = missingScriptsCount,
            warningCount = warnings.Count,
            warnings = warnings.ToArray()
        };

        return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(data));
    }

    private static SimpleUnityMcpResponse HandleSetTag(SimpleUnityMcpRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.targetPath))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "targetPath is required.");
        }

        if (string.IsNullOrWhiteSpace(request.tagName))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "tagName is required.");
        }

        GameObject target = ResolveGameObjectByPath(request.targetPath.Trim(), includeInactive: true);
        if (target == null)
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "not_found", $"GameObject not found: {request.targetPath}");
        }

        string requestedTag = request.tagName.Trim();
        string[] availableTags = InternalEditorUtility.tags ?? Array.Empty<string>();
        bool exists = false;
        for (int i = 0; i < availableTags.Length; i++)
        {
            if (string.Equals(availableTags[i], requestedTag, StringComparison.Ordinal))
            {
                exists = true;
                break;
            }
        }

        if (!exists)
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", $"Tag '{requestedTag}' does not exist.");
        }

        target.tag = requestedTag;
        if (target.scene.IsValid())
        {
            EditorSceneManager.MarkSceneDirty(target.scene);
        }

        SetTagData data = new SetTagData
        {
            updated = true,
            targetPath = BuildGameObjectPath(target),
            tagName = requestedTag
        };

        return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(data));
    }

    private static bool TryResolveLayer(string requestedLayer, out int layerIndex, out string layerName, out string error)
    {
        layerIndex = 0;
        layerName = string.Empty;
        error = string.Empty;
        string value = requestedLayer?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(value))
        {
            error = "layer is required.";
            return false;
        }

        if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedIndex))
        {
            if (parsedIndex < 0 || parsedIndex > 31)
            {
                error = $"Layer index out of range: {parsedIndex}.";
                return false;
            }

            layerIndex = parsedIndex;
            string resolvedName = LayerMask.LayerToName(parsedIndex);
            layerName = string.IsNullOrWhiteSpace(resolvedName) ? parsedIndex.ToString(CultureInfo.InvariantCulture) : resolvedName;
            return true;
        }

        int resolvedIndex = LayerMask.NameToLayer(value);
        if (resolvedIndex < 0)
        {
            error = $"Layer '{value}' does not exist.";
            return false;
        }

        layerIndex = resolvedIndex;
        layerName = value;
        return true;
    }

    private static SimpleUnityMcpResponse HandleManageComponent(SimpleUnityMcpRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.action))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "action is required.");
        }

        if (string.IsNullOrWhiteSpace(request.targetPath))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "targetPath is required.");
        }

        if (string.IsNullOrWhiteSpace(request.componentType))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "componentType is required.");
        }

        string action = request.action.Trim().ToLowerInvariant();
        GameObject target = ResolveGameObjectByPath(request.targetPath.Trim(), request.includeInactive);
        if (target == null)
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "not_found", $"GameObject not found: {request.targetPath}");
        }

        Type componentType = ResolveComponentType(request.componentType.Trim());
        if (componentType == null)
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "not_found", $"Component type not found: {request.componentType}");
        }

        Component component = target.GetComponent(componentType);
        switch (action)
        {
            case "add":
                if (component == null)
                {
                    if (!CanAddComponentToTarget(target, componentType, out string addValidationError))
                    {
                        return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", addValidationError);
                    }

                    if (!TryEnsureEditableStructuralMutation(target, out string ensureEditableError))
                    {
                        return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", ensureEditableError);
                    }

                    component = target.AddComponent(componentType);
                }
                break;
            case "remove":
                if (component == null)
                {
                    return SimpleUnityMcpResponse.CreateError(request.requestId, "not_found", $"Component '{componentType.Name}' not found on target.");
                }

                if (!TryEnsureEditableStructuralMutation(target, out string ensureEditableRemoveError))
                {
                    return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", ensureEditableRemoveError);
                }

                UnityEngine.Object.DestroyImmediate(component);
                component = null;
                break;
            case "set_property":
                if (component == null)
                {
                    return SimpleUnityMcpResponse.CreateError(request.requestId, "not_found", $"Component '{componentType.Name}' not found on target.");
                }
                if (string.IsNullOrWhiteSpace(request.propertyName))
                {
                    return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "propertyName is required for set_property.");
                }
                if (!TrySetMemberValue(component, request.propertyName.Trim(), request.value, out string setError))
                {
                    return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", setError);
                }
                break;
            default:
                return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", $"Unknown manage_component action '{request.action}'.");
        }

        EditorUtility.SetDirty(target);

        ManageComponentData data = new ManageComponentData
        {
            action = action,
            targetPath = request.targetPath.Trim(),
            componentType = componentType.Name,
            componentPresent = target.GetComponent(componentType) != null
        };

        return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(data));
    }

    private static bool CanAddComponentToTarget(GameObject target, Type componentType, out string error)
    {
        error = string.Empty;
        if (target == null || componentType == null)
        {
            return true;
        }

        // UGUI components are expected to live on RectTransform-based objects.
        if (typeof(UIBehaviour).IsAssignableFrom(componentType) && !(target.transform is RectTransform))
        {
            error = $"Cannot add '{componentType.Name}' to '{target.name}' because it is not a UI object (RectTransform).";
            return false;
        }

        return true;
    }

    private static bool TryEnsureEditableHierarchyMutation(GameObject child, GameObject parent, out string error)
    {
        error = string.Empty;
        HashSet<GameObject> unpackedRoots = new HashSet<GameObject>();
        return TryUnpackNearestPrefabInstanceRoot(child, unpackedRoots, out error) &&
               TryUnpackNearestPrefabInstanceRoot(parent, unpackedRoots, out error);
    }

    private static bool TryEnsureEditableStructuralMutation(GameObject target, out string error)
    {
        error = string.Empty;
        HashSet<GameObject> unpackedRoots = new HashSet<GameObject>();
        return TryUnpackNearestPrefabInstanceRoot(target, unpackedRoots, out error);
    }

    private static bool TryUnpackNearestPrefabInstanceRoot(GameObject target, HashSet<GameObject> unpackedRoots, out string error)
    {
        error = string.Empty;
        if (target == null || !PrefabUtility.IsPartOfPrefabInstance(target))
        {
            return true;
        }

        if (PrefabUtility.IsPartOfImmutablePrefab(target))
        {
            error = $"Object '{target.name}' is part of an immutable prefab instance and cannot be structurally modified.";
            return false;
        }

        GameObject nearestInstanceRoot = PrefabUtility.GetNearestPrefabInstanceRoot(target);
        if (nearestInstanceRoot == null)
        {
            return true;
        }

        if (!unpackedRoots.Add(nearestInstanceRoot))
        {
            return true;
        }

        try
        {
            PrefabUtility.UnpackPrefabInstance(
                nearestInstanceRoot,
                PrefabUnpackMode.OutermostRoot,
                InteractionMode.AutomatedAction);
            return true;
        }
        catch (Exception ex)
        {
            error = $"Failed to unpack prefab instance '{nearestInstanceRoot.name}': {ex.Message}";
            return false;
        }
    }

}
