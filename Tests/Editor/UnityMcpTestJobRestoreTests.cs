using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using System.IO;

public class UnityMcpTestJobRestoreTests
{
    private const string TestJobsSessionStateKey = "UnityMCP.TestJobs";

    [Serializable]
    private class PersistedJob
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
    }

    [Serializable]
    private class PersistedJobs
    {
        public string activeTestJobId;
        public long savedUnixMs;
        public PersistedJob[] jobs;
    }

    private Type serverType;
    private FieldInfo testJobsField;
    private FieldInfo activeTestJobIdField;
    private FieldInfo testSyncRootField;
    private MethodInfo restoreMethod;
    private MethodInfo finalizeFromResultsMethod;
    private MethodInfo preserveLeafCountsMethod;
    private IDictionary testJobsDictionary;
    private object testSyncRoot;

    private readonly List<KeyValuePair<object, object>> testJobsSnapshot = new();
    private string activeJobSnapshot;
    private string sessionSnapshot;
    private string testResultsPath;
    private bool hadTestResultsFile;
    private string testResultsSnapshot;

    [SetUp]
    public void SetUp()
    {
        serverType = typeof(UnityMCPServer);
        testJobsField = serverType.GetField("TestJobs", BindingFlags.Static | BindingFlags.NonPublic);
        activeTestJobIdField = serverType.GetField("activeTestJobId", BindingFlags.Static | BindingFlags.NonPublic);
        testSyncRootField = serverType.GetField("TestSyncRoot", BindingFlags.Static | BindingFlags.NonPublic);
        restoreMethod = serverType.GetMethod("RestoreTestJobsFromSessionState", BindingFlags.Static | BindingFlags.NonPublic);
        finalizeFromResultsMethod = serverType.GetMethod("TryFinalizeRunningJobFromLatestResultsLocked", BindingFlags.Static | BindingFlags.NonPublic);
        preserveLeafCountsMethod = serverType.GetMethod("ShouldPreserveLeafCountsOnRunFinished", BindingFlags.Static | BindingFlags.NonPublic);

        Assert.IsNotNull(testJobsField, "Missing UnityMCPServer.TestJobs field.");
        Assert.IsNotNull(activeTestJobIdField, "Missing UnityMCPServer.activeTestJobId field.");
        Assert.IsNotNull(testSyncRootField, "Missing UnityMCPServer.TestSyncRoot field.");
        Assert.IsNotNull(restoreMethod, "Missing UnityMCPServer.RestoreTestJobsFromSessionState method.");
        Assert.IsNotNull(finalizeFromResultsMethod, "Missing UnityMCPServer.TryFinalizeRunningJobFromLatestResultsLocked method.");
        Assert.IsNotNull(preserveLeafCountsMethod, "Missing UnityMCPServer.ShouldPreserveLeafCountsOnRunFinished method.");

        testJobsDictionary = testJobsField.GetValue(null) as IDictionary;
        testSyncRoot = testSyncRootField.GetValue(null);
        Assert.IsNotNull(testJobsDictionary, "Failed to access UnityMCPServer.TestJobs dictionary.");
        Assert.IsNotNull(testSyncRoot, "Failed to access UnityMCPServer.TestSyncRoot.");

        lock (testSyncRoot)
        {
            testJobsSnapshot.Clear();
            foreach (DictionaryEntry entry in testJobsDictionary)
            {
                testJobsSnapshot.Add(new KeyValuePair<object, object>(entry.Key, entry.Value));
            }

            activeJobSnapshot = activeTestJobIdField.GetValue(null) as string;
        }

        sessionSnapshot = SessionState.GetString(TestJobsSessionStateKey, string.Empty);

        testResultsPath = Path.Combine(Application.persistentDataPath, "TestResults.xml");
        hadTestResultsFile = File.Exists(testResultsPath);
        testResultsSnapshot = hadTestResultsFile ? File.ReadAllText(testResultsPath) : string.Empty;
    }

    [TearDown]
    public void TearDown()
    {
        lock (testSyncRoot)
        {
            testJobsDictionary.Clear();
            for (int i = 0; i < testJobsSnapshot.Count; i++)
            {
                testJobsDictionary[testJobsSnapshot[i].Key] = testJobsSnapshot[i].Value;
            }

            activeTestJobIdField.SetValue(null, activeJobSnapshot);
        }

        SessionState.SetString(TestJobsSessionStateKey, sessionSnapshot ?? string.Empty);

        if (hadTestResultsFile)
        {
            File.WriteAllText(testResultsPath, testResultsSnapshot ?? string.Empty);
        }
        else if (File.Exists(testResultsPath))
        {
            File.Delete(testResultsPath);
        }
    }

    [Test]
    public void RestoreTestJobsFromSessionState_KeepsRecentRunningJobActiveAcrossReload()
    {
        string jobId = "restore_recent_running";
        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        PersistedJobs payload = new PersistedJobs
        {
            activeTestJobId = jobId,
            savedUnixMs = nowMs,
            jobs = new[]
            {
                new PersistedJob
                {
                    jobId = jobId,
                    status = "running",
                    mode = "PlayMode",
                    startedUnixMs = nowMs - 1000,
                    lastUpdateUnixMs = nowMs - 500,
                    currentTestFullName = "Sample.Test",
                    error = string.Empty,
                    filterSummary = "groupNames=Sample"
                }
            }
        };

        SessionState.SetString(TestJobsSessionStateKey, JsonUtility.ToJson(payload));

        lock (testSyncRoot)
        {
            testJobsDictionary.Clear();
            activeTestJobIdField.SetValue(null, null);
        }

        restoreMethod.Invoke(null, null);

        lock (testSyncRoot)
        {
            Assert.AreEqual(jobId, activeTestJobIdField.GetValue(null) as string);
            Assert.IsTrue(testJobsDictionary.Contains(jobId));
            object job = testJobsDictionary[jobId];
            Assert.AreEqual("running", ReadStringField(job, "status"));
            Assert.AreEqual(0L, ReadLongField(job, "finishedUnixMs"));
        }
    }

    [Test]
    public void RestoreTestJobsFromSessionState_MarksStaleRunningJobInterrupted()
    {
        string jobId = "restore_stale_running";
        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        PersistedJobs payload = new PersistedJobs
        {
            activeTestJobId = jobId,
            savedUnixMs = nowMs - 600_000,
            jobs = new[]
            {
                new PersistedJob
                {
                    jobId = jobId,
                    status = "running",
                    mode = "PlayMode",
                    startedUnixMs = nowMs - 700_000,
                    lastUpdateUnixMs = nowMs - 600_000,
                    currentTestFullName = "Sample.Test",
                    error = string.Empty,
                    filterSummary = "groupNames=Sample"
                }
            }
        };

        SessionState.SetString(TestJobsSessionStateKey, JsonUtility.ToJson(payload));

        lock (testSyncRoot)
        {
            testJobsDictionary.Clear();
            activeTestJobIdField.SetValue(null, null);
        }

        restoreMethod.Invoke(null, null);

        lock (testSyncRoot)
        {
            Assert.IsNull(activeTestJobIdField.GetValue(null) as string);
            Assert.IsTrue(testJobsDictionary.Contains(jobId));
            object job = testJobsDictionary[jobId];
            Assert.AreEqual("interrupted", ReadStringField(job, "status"));
            Assert.Greater(ReadLongField(job, "finishedUnixMs"), 0L);
        }
    }

    [Test]
    public void TryFinalizeRunningJobFromLatestResultsLocked_CompletesRunningJobFromResultsXml()
    {
        string jobId = "running_job_to_finalize";
        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        PersistedJobs payload = new PersistedJobs
        {
            activeTestJobId = jobId,
            savedUnixMs = nowMs,
            jobs = new[]
            {
                new PersistedJob
                {
                    jobId = jobId,
                    status = "running",
                    mode = "PlayMode",
                    startedUnixMs = nowMs - 2000,
                    lastUpdateUnixMs = nowMs - 1000,
                    error = string.Empty,
                    filterSummary = "groupNames=Sample"
                }
            }
        };

        File.WriteAllText(
            testResultsPath,
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n" +
            "<test-run result=\"Passed\" total=\"1\" passed=\"1\" failed=\"0\" skipped=\"0\" duration=\"0.25\" " +
            $"start-time=\"{FormatResultsTimestamp(nowMs - 1500)}\" end-time=\"{FormatResultsTimestamp(nowMs - 500)}\">" +
            "<test-suite type=\"TestSuite\" name=\"UnityMCP.Tests\">" +
            "<properties><property name=\"platform\" value=\"PlayMode\" /></properties>" +
            "</test-suite></test-run>");

        SessionState.SetString(TestJobsSessionStateKey, JsonUtility.ToJson(payload));

        lock (testSyncRoot)
        {
            testJobsDictionary.Clear();
            activeTestJobIdField.SetValue(null, null);
        }

        restoreMethod.Invoke(null, null);

        lock (testSyncRoot)
        {
            object job = testJobsDictionary[jobId];
            object result = finalizeFromResultsMethod.Invoke(null, new[] { job });
            Assert.IsTrue(result is bool finalized && finalized);
            Assert.AreEqual("succeeded", ReadStringField(job, "status"));
            Assert.AreEqual(1, ReadIntField(job, "totalTests"));
            Assert.AreEqual(1, ReadIntField(job, "passed"));
            Assert.AreEqual(0, ReadIntField(job, "failed"));
            Assert.IsNull(activeTestJobIdField.GetValue(null) as string);
        }
    }

    [Test]
    public void TryFinalizeRunningJobFromLatestResultsLocked_IgnoresResultsXmlWithMismatchedPlatform()
    {
        string jobId = "running_job_wrong_platform";
        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        PersistedJobs payload = new PersistedJobs
        {
            activeTestJobId = jobId,
            savedUnixMs = nowMs,
            jobs = new[]
            {
                new PersistedJob
                {
                    jobId = jobId,
                    status = "running",
                    mode = "PlayMode",
                    startedUnixMs = nowMs - 2000,
                    lastUpdateUnixMs = nowMs - 1000,
                    error = string.Empty,
                    filterSummary = "groupNames=Sample"
                }
            }
        };

        File.WriteAllText(
            testResultsPath,
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n" +
            "<test-run result=\"Passed\" total=\"5\" passed=\"5\" failed=\"0\" skipped=\"0\" duration=\"0.25\" " +
            $"start-time=\"{FormatResultsTimestamp(nowMs - 1500)}\" end-time=\"{FormatResultsTimestamp(nowMs - 500)}\">" +
            "<test-suite type=\"TestSuite\" name=\"UnityMCP.Tests\">" +
            "<properties><property name=\"platform\" value=\"EditMode\" /></properties>" +
            "</test-suite></test-run>");

        SessionState.SetString(TestJobsSessionStateKey, JsonUtility.ToJson(payload));

        lock (testSyncRoot)
        {
            testJobsDictionary.Clear();
            activeTestJobIdField.SetValue(null, null);
        }

        restoreMethod.Invoke(null, null);

        lock (testSyncRoot)
        {
            object job = testJobsDictionary[jobId];
            object result = finalizeFromResultsMethod.Invoke(null, new[] { job });
            Assert.IsTrue(result is bool finalized && !finalized);
            Assert.AreEqual("running", ReadStringField(job, "status"));
            Assert.AreEqual(0, ReadIntField(job, "totalTests"));
            Assert.AreEqual(jobId, activeTestJobIdField.GetValue(null) as string);
        }
    }

    [Test]
    public void TryFinalizeRunningJobFromLatestResultsLocked_IgnoresResultsXmlThatEndedBeforeJobStarted()
    {
        string jobId = "running_job_stale_results";
        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        PersistedJobs payload = new PersistedJobs
        {
            activeTestJobId = jobId,
            savedUnixMs = nowMs,
            jobs = new[]
            {
                new PersistedJob
                {
                    jobId = jobId,
                    status = "running",
                    mode = "EditMode",
                    startedUnixMs = nowMs,
                    lastUpdateUnixMs = nowMs,
                    error = string.Empty,
                    filterSummary = "groupNames=Sample"
                }
            }
        };

        File.WriteAllText(
            testResultsPath,
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n" +
            "<test-run result=\"Passed\" total=\"5\" passed=\"5\" failed=\"0\" skipped=\"0\" duration=\"0.25\" " +
            $"start-time=\"{FormatResultsTimestamp(nowMs - 20000)}\" end-time=\"{FormatResultsTimestamp(nowMs - 10000)}\">" +
            "<test-suite type=\"TestSuite\" name=\"UnityMCP.Tests\">" +
            "<properties><property name=\"platform\" value=\"EditMode\" /></properties>" +
            "</test-suite></test-run>");

        SessionState.SetString(TestJobsSessionStateKey, JsonUtility.ToJson(payload));

        lock (testSyncRoot)
        {
            testJobsDictionary.Clear();
            activeTestJobIdField.SetValue(null, null);
        }

        restoreMethod.Invoke(null, null);

        lock (testSyncRoot)
        {
            object job = testJobsDictionary[jobId];
            object result = finalizeFromResultsMethod.Invoke(null, new[] { job });
            Assert.IsTrue(result is bool finalized && !finalized);
            Assert.AreEqual("running", ReadStringField(job, "status"));
            Assert.AreEqual(0, ReadIntField(job, "completedTests"));
            Assert.AreEqual(jobId, activeTestJobIdField.GetValue(null) as string);
        }
    }

    [TestCase("Skipped:Ignored", 1, 0, true)]
    [TestCase("Skipped", 1, 0, true)]
    [TestCase("Failed", 1, 0, false)]
    [TestCase("Skipped:Ignored", 1, 1, false)]
    [TestCase("", 1, 0, false)]
    [TestCase("Skipped:Ignored", 0, 0, false)]
    public void ShouldPreserveLeafCountsOnRunFinished_ReturnsExpected(
        string resultState,
        int aggregateFailCount,
        int recordedFailureCount,
        bool expected)
    {
        object value = preserveLeafCountsMethod.Invoke(null, new object[] { resultState, aggregateFailCount, recordedFailureCount });
        Assert.IsTrue(value is bool);
        Assert.AreEqual(expected, (bool)value);
    }

    private static string ReadStringField(object target, string fieldName)
    {
        FieldInfo field = target.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        Assert.IsNotNull(field, $"Missing field {fieldName}.");
        return field.GetValue(target) as string ?? string.Empty;
    }

    private static long ReadLongField(object target, string fieldName)
    {
        FieldInfo field = target.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        Assert.IsNotNull(field, $"Missing field {fieldName}.");
        object value = field.GetValue(target);
        return value is long typed ? typed : 0L;
    }

    private static int ReadIntField(object target, string fieldName)
    {
        FieldInfo field = target.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        Assert.IsNotNull(field, $"Missing field {fieldName}.");
        object value = field.GetValue(target);
        return value is int typed ? typed : 0;
    }

    private static string FormatResultsTimestamp(long unixMs)
    {
        return DateTimeOffset.FromUnixTimeMilliseconds(unixMs).UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss'Z'");
    }
}
