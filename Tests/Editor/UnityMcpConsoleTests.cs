using System;
using System.Reflection;
using NUnit.Framework;
using UnityEditor;

public class UnityMcpConsoleTests
{
    [TestCase("Log", "log")]
    [TestCase("ScriptingLog", "log")]
    [TestCase("ScriptingWarning", "warning")]
    [TestCase("AssetImportWarning", "warning")]
    [TestCase("ScriptCompileWarning", "warning")]
    [TestCase("Error", "error")]
    [TestCase("Assert", "error")]
    [TestCase("Fatal", "error")]
    [TestCase("ScriptingError", "error")]
    [TestCase("AssetImportError", "error")]
    [TestCase("ScriptCompileError", "error")]
    [TestCase("GraphCompileError", "error")]
    [TestCase("ScriptingException", "error")]
    [TestCase("ScriptingAssertion", "error")]
    [TestCase("ScriptingWarning, ScriptingError", "error")]
    public void NormalizeLogType_MatchesUnityConsoleModes(string modes, string expected)
    {
        AssertLogType("UnityEditor.ConsoleWindow+Mode", modes, expected);
    }

    [TestCase("DebugLog, kStacktraceIsPostprocessed", "log")]
    [TestCase("DebugWarning, kDontExtractStacktrace", "warning")]
    [TestCase("DebugError", "error")]
    [TestCase("DebugException", "error")]
    [TestCase("DebugAssert", "error")]
    public void NormalizeLogType_IgnoresStackTraceFlags(string flags, string expected)
    {
        AssertLogType("UnityEditor.LogMessageFlags", flags, expected);
    }

    private static void AssertLogType(string enumName, string flags, string expected)
    {
        // Read the running Editor's values so the test catches changes in Unity's bit layout.
        Type enumType = typeof(EditorApplication).Assembly.GetType(enumName, throwOnError: true);
        int mode = Convert.ToInt32(Enum.Parse(enumType, flags));
        MethodInfo normalize = typeof(UnityMCPServer).GetMethod(
            "NormalizeLogType", BindingFlags.Static | BindingFlags.NonPublic);

        Assert.IsNotNull(normalize);
        Assert.AreEqual(expected, normalize.Invoke(null, new object[] { mode }), flags);
    }
}
