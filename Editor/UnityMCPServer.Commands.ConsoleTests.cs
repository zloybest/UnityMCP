using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Xml.Linq;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEditor.SceneManagement;
using UnityEditor.TestTools.TestRunner.Api;
using UnityEngine;
using UnityEngine.SceneManagement;

public static partial class UnityMCPServer
{
    private const string TestJobsSessionStateKey = "UnityMCP.TestJobs";
    private const long RunningTestRestoreStaleTimeoutMs = 120000;
    private const string DefaultTestResultsFileName = "TestResults.xml";

    private static bool EnsureConsoleReflectionInitialized(out string error)
    {
        if (logReflectionInitialized)
        {
            error = string.Empty;
            return true;
        }

        try
        {
            Type logEntriesType = typeof(EditorApplication).Assembly.GetType("UnityEditor.LogEntries");
            if (logEntriesType == null)
            {
                throw new InvalidOperationException("Could not resolve UnityEditor.LogEntries.");
            }

            BindingFlags staticFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            BindingFlags instanceFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

            logStartGettingEntriesMethod = logEntriesType.GetMethod("StartGettingEntries", staticFlags);
            logEndGettingEntriesMethod = logEntriesType.GetMethod("EndGettingEntries", staticFlags);
            logGetCountMethod = logEntriesType.GetMethod("GetCount", staticFlags);
            logGetEntryMethod = logEntriesType.GetMethod("GetEntryInternal", staticFlags);
            logClearMethod = logEntriesType.GetMethod("Clear", staticFlags);
            logEntryType = typeof(EditorApplication).Assembly.GetType("UnityEditor.LogEntry");

            if (logStartGettingEntriesMethod == null || logEndGettingEntriesMethod == null ||
                logGetCountMethod == null || logGetEntryMethod == null || logClearMethod == null || logEntryType == null)
            {
                throw new InvalidOperationException("Could not bind internal LogEntries methods.");
            }

            logModeField = logEntryType.GetField("mode", instanceFlags);
            logMessageField = logEntryType.GetField("message", instanceFlags);
            logConditionField = logEntryType.GetField("condition", instanceFlags);
            logStackTraceField = logEntryType.GetField("stackTrace", instanceFlags);
            logCallstackField = logEntryType.GetField("callstack", instanceFlags);
            logFileField = logEntryType.GetField("file", instanceFlags);
            logLineField = logEntryType.GetField("line", instanceFlags);

            if (logModeField == null)
            {
                throw new InvalidOperationException("Could not bind LogEntry.mode.");
            }

            logReflectionInitialized = true;
            error = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            error = $"Console reflection init failed: {ex.Message}";
            return false;
        }
    }

    private static bool EnsureTestRunnerInitialized(out string error)
    {
        if (testRunnerApi != null && testCallbacks != null)
        {
            error = string.Empty;
            return true;
        }

        try
        {
            testRunnerApi = ScriptableObject.CreateInstance<TestRunnerApi>();
            testCallbacks = ScriptableObject.CreateInstance<UnityMcpTestCallbacks>();
            testCallbacks.hideFlags = HideFlags.HideAndDontSave;
            testRunnerApi.RegisterCallbacks(testCallbacks);
            error = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            error = $"Failed to initialize test runner API: {ex.Message}";
            return false;
        }
    }

    private static void TrimOldTestJobsLocked()
    {
        if (TestJobs.Count <= MaxStoredTestJobs)
        {
            return;
        }

        List<TestJobState> jobs = new List<TestJobState>(TestJobs.Values);
        jobs.Sort((a, b) => b.lastUpdateUnixMs.CompareTo(a.lastUpdateUnixMs));
        for (int i = MaxStoredTestJobs; i < jobs.Count; i++)
        {
            if (!string.IsNullOrEmpty(activeTestJobId) && jobs[i].jobId == activeTestJobId)
            {
                continue;
            }

            TestJobs.Remove(jobs[i].jobId);
        }

        PersistTestJobsLocked();
    }

    private static TestMode ParseTestMode(string modeText)
    {
        if (!string.IsNullOrWhiteSpace(modeText) &&
            modeText.Trim().Equals("PlayMode", StringComparison.OrdinalIgnoreCase))
        {
            return TestMode.PlayMode;
        }

        return TestMode.EditMode;
    }

    private static HashSet<string> ParseLogTypes(string typesText)
    {
        HashSet<string> result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(typesText))
        {
            string[] tokens = typesText.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string token in tokens)
            {
                string normalized = token.Trim().ToLowerInvariant();
                if (normalized == "exception" || normalized == "assert")
                {
                    normalized = "error";
                }

                if (normalized == "info")
                {
                    normalized = "log";
                }

                if (normalized == "error" || normalized == "warning" || normalized == "log")
                {
                    result.Add(normalized);
                }
            }
        }

        if (result.Count == 0)
        {
            result.Add("error");
            result.Add("warning");
            result.Add("log");
        }

        return result;
    }

    private static int ReadIntField(FieldInfo field, object target)
    {
        if (field == null || target == null)
        {
            return 0;
        }

        // LogEntry.mode can be an int or an int-backed LogMessageFlags enum.
        return Convert.ToInt32(field.GetValue(target), CultureInfo.InvariantCulture);
    }

    private static string ReadStringField(FieldInfo field, object target)
    {
        if (field == null || target == null)
        {
            return string.Empty;
        }

        return field.GetValue(target) as string ?? string.Empty;
    }

    private static string ReadStackTrace(object logEntry, string messageFallback)
    {
        string stack = ReadStringField(logStackTraceField, logEntry);
        if (string.IsNullOrEmpty(stack))
        {
            stack = ReadStringField(logCallstackField, logEntry);
        }

        if (!string.IsNullOrEmpty(stack))
        {
            return stack;
        }

        int firstBreak = messageFallback?.IndexOf('\n') ?? -1;
        if (firstBreak >= 0 && firstBreak + 1 < messageFallback.Length)
        {
            return messageFallback.Substring(firstBreak + 1).Trim();
        }

        return string.Empty;
    }

    private static string GetFirstLine(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        int breakIndex = text.IndexOfAny(new[] { '\r', '\n' });
        if (breakIndex < 0)
        {
            return text;
        }

        return text.Substring(0, breakIndex);
    }

    private static string NormalizeLogType(int mode)
    {
        // UnityEditor.ConsoleWindow.Mode also carries stack trace and display flags.
        // Only the severity bits participate in the Console's error and warning filters.
        const int modeError = 1 << 0;
        const int modeAssert = 1 << 1;
        const int modeFatal = 1 << 4;
        const int modeAssetImportError = 1 << 6;
        const int modeAssetImportWarning = 1 << 7;
        const int modeScriptingError = 1 << 8;
        const int modeScriptingWarning = 1 << 9;
        const int modeScriptCompileError = 1 << 11;
        const int modeScriptCompileWarning = 1 << 12;
        const int modeScriptingException = 1 << 17;
        const int modeGraphCompileError = 1 << 20;
        const int modeScriptingAssertion = 1 << 21;

        const int errorMask = modeError | modeAssert | modeFatal | modeAssetImportError |
            modeScriptingError | modeScriptCompileError | modeScriptingException |
            modeGraphCompileError | modeScriptingAssertion;
        const int warningMask = modeAssetImportWarning | modeScriptingWarning | modeScriptCompileWarning;

        if ((mode & errorMask) != 0)
        {
            return "error";
        }

        return (mode & warningMask) != 0 ? "warning" : "log";
    }

    private static int CountLeafTests(ITestAdaptor test)
    {
        if (test == null)
        {
            return 0;
        }

        if (!test.HasChildren || test.Children == null)
        {
            return 1;
        }

        int count = 0;
        foreach (ITestAdaptor child in test.Children)
        {
            count += CountLeafTests(child);
        }

        return count;
    }

    private static TestJobState CloneJobState(TestJobState source)
    {
        TestJobState clone = new TestJobState
        {
            jobId = source.jobId,
            status = source.status,
            mode = source.mode,
            startedUnixMs = source.startedUnixMs,
            finishedUnixMs = source.finishedUnixMs,
            lastUpdateUnixMs = source.lastUpdateUnixMs,
            totalTests = source.totalTests,
            completedTests = source.completedTests,
            passed = source.passed,
            failed = source.failed,
            skipped = source.skipped,
            currentTestFullName = source.currentTestFullName,
            lastFinishedTestFullName = source.lastFinishedTestFullName,
            durationSeconds = source.durationSeconds,
            error = source.error,
            filterSummary = source.filterSummary,
            failures = source.failures == null ? new TestFailureData[0] : (TestFailureData[])source.failures.Clone(),
            completedLeafTestNames = source.completedLeafTestNames == null
                ? new string[0]
                : (string[])source.completedLeafTestNames.Clone()
        };

        return clone;
    }

    private static void OnTestRunStarted(ITestAdaptor testsToRun)
    {
        lock (TestSyncRoot)
        {
            if (string.IsNullOrEmpty(activeTestJobId) || !TestJobs.TryGetValue(activeTestJobId, out TestJobState job))
            {
                return;
            }

            job.totalTests = CountLeafTests(testsToRun);
            job.completedLeafTestNames = new string[0];
            job.lastUpdateUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            PersistTestJobsLocked();
        }
    }

    private static string GetDefaultTestResultsPath()
    {
        return Path.Combine(Application.persistentDataPath, DefaultTestResultsFileName);
    }

    private static void TryDeleteDefaultTestResultsFile()
    {
        string resultsPath = GetDefaultTestResultsPath();
        if (!File.Exists(resultsPath))
        {
            return;
        }

        try
        {
            File.Delete(resultsPath);
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"[UnityMCP] Failed to delete stale test results at {resultsPath}: {ex.Message}");
        }
    }

    private static void OnTestStarted(ITestAdaptor test)
    {
        string fullName = test?.FullName;
        if (string.IsNullOrWhiteSpace(fullName))
        {
            fullName = test?.Name ?? string.Empty;
        }

        lock (TestSyncRoot)
        {
            if (string.IsNullOrEmpty(activeTestJobId) || !TestJobs.TryGetValue(activeTestJobId, out TestJobState job))
            {
                return;
            }

            job.currentTestFullName = fullName;
            job.lastUpdateUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            PersistTestJobsLocked();
        }
    }

    private static void OnTestFinished(ITestResultAdaptor result)
    {
        if (result == null || result.HasChildren)
        {
            return;
        }

        string fullName = result.Test?.FullName;
        if (string.IsNullOrWhiteSpace(fullName))
        {
            fullName = result.Test?.Name ?? string.Empty;
        }

        string dedupeKey = result.Test?.Id;
        if (string.IsNullOrWhiteSpace(dedupeKey))
        {
            dedupeKey = fullName;
        }

        string resultState = result.ResultState ?? string.Empty;
        string normalized = resultState.Trim().ToLowerInvariant();

        lock (TestSyncRoot)
        {
            if (string.IsNullOrEmpty(activeTestJobId) || !TestJobs.TryGetValue(activeTestJobId, out TestJobState job))
            {
                return;
            }

            HashSet<string> completedLeafNames = new HashSet<string>(job.completedLeafTestNames ?? new string[0], StringComparer.Ordinal);
            if (!string.IsNullOrWhiteSpace(dedupeKey) && !completedLeafNames.Add(dedupeKey))
            {
                job.lastUpdateUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                PersistTestJobsLocked();
                return;
            }

            job.completedLeafTestNames = new List<string>(completedLeafNames).ToArray();
            job.completedTests += 1;
            job.lastFinishedTestFullName = fullName;
            job.currentTestFullName = string.Empty;
            job.lastUpdateUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            if (normalized.Contains("passed"))
            {
                job.passed += 1;
            }
            else if (normalized.Contains("skipped") || normalized.Contains("ignored") || normalized.Contains("inconclusive"))
            {
                job.skipped += 1;
            }
            else
            {
                job.failed += 1;
                List<TestFailureData> failures = new List<TestFailureData>(job.failures ?? new TestFailureData[0]);
                if (failures.Count < 20)
                {
                    failures.Add(new TestFailureData
                    {
                        fullName = fullName,
                        message = result.Message ?? string.Empty
                    });
                    job.failures = failures.ToArray();
                }
            }

            PersistTestJobsLocked();
        }
    }

    private static void OnTestRunFinished(ITestResultAdaptor result)
    {
        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        lock (TestSyncRoot)
        {
            if (string.IsNullOrEmpty(activeTestJobId) || !TestJobs.TryGetValue(activeTestJobId, out TestJobState job))
            {
                return;
            }

            if (TryFinalizeRunningJobFromLatestResultsLocked(job))
            {
                return;
            }

            int passCount = Mathf.Max(0, result?.PassCount ?? 0);
            int failCount = Mathf.Max(0, result?.FailCount ?? 0);
            int skipCount = Mathf.Max(0, result?.SkipCount ?? 0) + Mathf.Max(0, result?.InconclusiveCount ?? 0);
            int completedCount = passCount + failCount + skipCount;
            string resultState = (result?.ResultState ?? string.Empty).Trim();
            bool preserveLeafCounts = ShouldPreserveLeafCountsOnRunFinished(
                resultState,
                failCount,
                job.failures == null ? 0 : job.failures.Length);

            if (completedCount > 0 && !preserveLeafCounts)
            {
                job.passed = passCount;
                job.failed = failCount;
                job.skipped = skipCount;
                job.completedTests = completedCount;
                job.totalTests = Mathf.Max(job.totalTests, completedCount);
            }

            job.status = job.failed > 0 ? "failed" : "succeeded";
            job.finishedUnixMs = nowMs;
            job.lastUpdateUnixMs = nowMs;
            job.currentTestFullName = string.Empty;
            job.durationSeconds = result == null ? 0f : (float)result.Duration;

            if (job.failed > 0 && string.IsNullOrEmpty(job.error))
            {
                job.error = "One or more tests failed.";
            }

            job.completedLeafTestNames = new string[0];
            activeTestJobId = null;
            PersistTestJobsLocked();
        }
    }

    private static bool ShouldPreserveLeafCountsOnRunFinished(string resultState, int aggregateFailCount, int recordedFailureCount)
    {
        if (aggregateFailCount <= 0 || recordedFailureCount > 0 || string.IsNullOrWhiteSpace(resultState))
        {
            return false;
        }

        return resultState.IndexOf("ignored", StringComparison.OrdinalIgnoreCase) >= 0 ||
               resultState.IndexOf("skipped", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private static void PersistTestJobsLocked()
    {
        PersistedTestJobsData persisted = new PersistedTestJobsData
        {
            activeTestJobId = activeTestJobId ?? string.Empty,
            savedUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            jobs = BuildPersistedJobsArrayLocked()
        };

        string json = JsonUtility.ToJson(persisted);
        SessionState.SetString(TestJobsSessionStateKey, json);
    }

    private static TestJobState[] BuildPersistedJobsArrayLocked()
    {
        if (TestJobs.Count == 0)
        {
            return new TestJobState[0];
        }

        List<TestJobState> jobs = new List<TestJobState>(TestJobs.Count);
        foreach (TestJobState job in TestJobs.Values)
        {
            if (job == null || string.IsNullOrWhiteSpace(job.jobId))
            {
                continue;
            }

            jobs.Add(CloneJobState(job));
        }

        return jobs.ToArray();
    }

    private static void RestoreTestJobsFromSessionState()
    {
        string json = SessionState.GetString(TestJobsSessionStateKey, string.Empty);
        if (string.IsNullOrWhiteSpace(json))
        {
            return;
        }

        PersistedTestJobsData persisted = null;
        try
        {
            persisted = JsonUtility.FromJson<PersistedTestJobsData>(json);
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"[UnityMCP] Failed to restore persisted test jobs: {ex.Message}");
        }

        lock (TestSyncRoot)
        {
            TestJobs.Clear();
            activeTestJobId = null;

            if (persisted?.jobs != null)
            {
                for (int i = 0; i < persisted.jobs.Length; i++)
                {
                    TestJobState restored = persisted.jobs[i];
                    if (restored == null || string.IsNullOrWhiteSpace(restored.jobId))
                    {
                        continue;
                    }

                    if (string.Equals(restored.status, "running", StringComparison.OrdinalIgnoreCase))
                    {
                        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                        long referenceMs = Math.Max(restored.lastUpdateUnixMs, persisted?.savedUnixMs ?? 0L);
                        long ageMs = referenceMs > 0 ? nowMs - referenceMs : long.MaxValue;

                        if (ageMs >= RunningTestRestoreStaleTimeoutMs)
                        {
                            restored.status = "interrupted";
                            restored.finishedUnixMs = nowMs;
                            restored.lastUpdateUnixMs = nowMs;
                            restored.currentTestFullName = string.Empty;
                            if (string.IsNullOrWhiteSpace(restored.error))
                            {
                                restored.error = "Test run marked interrupted after domain reload because job state was stale.";
                            }
                        }
                        else
                        {
                            // Keep active test jobs running across expected domain reloads (notably PlayMode runs).
                            restored.lastUpdateUnixMs = nowMs;
                        }
                    }

                    TestJobs[restored.jobId] = restored;
                }
            }

            if (!string.IsNullOrWhiteSpace(persisted?.activeTestJobId) &&
                TestJobs.TryGetValue(persisted.activeTestJobId, out TestJobState active) &&
                string.Equals(active.status, "running", StringComparison.OrdinalIgnoreCase))
            {
                activeTestJobId = persisted.activeTestJobId;
            }

            TrimOldTestJobsLocked();
            PersistTestJobsLocked();
        }
    }

    private static bool TryFinalizeRunningJobFromLatestResultsLocked(TestJobState job)
    {
        if (job == null || !string.Equals(job.status, "running", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string resultsPath = GetDefaultTestResultsPath();
        if (!File.Exists(resultsPath))
        {
            return false;
        }

        DateTime writeUtc = File.GetLastWriteTimeUtc(resultsPath);
        long writeUnixMs = new DateTimeOffset(writeUtc).ToUnixTimeMilliseconds();
        if (writeUnixMs <= 0 || writeUnixMs < job.startedUnixMs)
        {
            return false;
        }

        XDocument doc;
        try
        {
            doc = XDocument.Load(resultsPath);
        }
        catch
        {
            return false;
        }

        XElement root = doc.Root;
        if (root == null || !string.Equals(root.Name.LocalName, "test-run", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!DoesResultsXmlMatchRunningJob(root, job))
        {
            return false;
        }

        int total = ParseIntAttribute(root, "total");
        int passed = ParseIntAttribute(root, "passed");
        int failed = ParseIntAttribute(root, "failed");
        int skipped = ParseIntAttribute(root, "skipped");
        float durationSeconds = ParseFloatAttribute(root, "duration");
        string result = (root.Attribute("result")?.Value ?? string.Empty).Trim();

        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        job.status = failed > 0 || result.IndexOf("failed", StringComparison.OrdinalIgnoreCase) >= 0
            ? "failed"
            : "succeeded";
        job.totalTests = total;
        job.passed = passed;
        job.failed = failed;
        job.skipped = skipped;
        job.completedTests = Mathf.Max(0, passed + failed + skipped);
        job.currentTestFullName = string.Empty;
        job.finishedUnixMs = nowMs;
        job.lastUpdateUnixMs = nowMs;
        job.durationSeconds = durationSeconds;
        job.completedLeafTestNames = new string[0];
        if (job.status == "failed" && string.IsNullOrWhiteSpace(job.error))
        {
            job.error = "One or more tests failed.";
        }

        if (string.Equals(activeTestJobId, job.jobId, StringComparison.Ordinal))
        {
            activeTestJobId = null;
        }

        PersistTestJobsLocked();
        return true;
    }

    private static bool DoesResultsXmlMatchRunningJob(XElement root, TestJobState job)
    {
        if (root == null || job == null)
        {
            return false;
        }

        string platform = ReadTestRunPlatform(root);
        if (!string.IsNullOrWhiteSpace(platform) &&
            !string.Equals(platform, job.mode ?? string.Empty, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        const long allowedClockSkewMs = 1000;
        long xmlStartUnixMs = ParseTestRunTimestampAttribute(root, "start-time");
        if (xmlStartUnixMs > 0 && xmlStartUnixMs + allowedClockSkewMs < job.startedUnixMs)
        {
            return false;
        }

        long xmlEndUnixMs = ParseTestRunTimestampAttribute(root, "end-time");
        if (xmlEndUnixMs > 0 && xmlEndUnixMs + allowedClockSkewMs < job.startedUnixMs)
        {
            return false;
        }

        return true;
    }

    private static string ReadTestRunPlatform(XElement root)
    {
        foreach (XElement property in root.Descendants("property"))
        {
            string name = (property?.Attribute("name")?.Value ?? string.Empty).Trim();
            if (!string.Equals(name, "platform", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            return (property.Attribute("value")?.Value ?? string.Empty).Trim();
        }

        return string.Empty;
    }

    private static long ParseTestRunTimestampAttribute(XElement element, string name)
    {
        string value = element?.Attribute(name)?.Value;
        if (string.IsNullOrWhiteSpace(value))
        {
            return 0L;
        }

        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset parsed)
            ? parsed.ToUniversalTime().ToUnixTimeMilliseconds()
            : 0L;
    }

    private static int ParseIntAttribute(XElement element, string name)
    {
        string value = element?.Attribute(name)?.Value;
        if (string.IsNullOrWhiteSpace(value))
        {
            return 0;
        }

        return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)
            ? parsed
            : 0;
    }

    private static float ParseFloatAttribute(XElement element, string name)
    {
        string value = element?.Attribute(name)?.Value;
        if (string.IsNullOrWhiteSpace(value))
        {
            return 0f;
        }

        value = value.Replace(',', '.');
        return float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed)
            ? parsed
            : 0f;
    }

}
