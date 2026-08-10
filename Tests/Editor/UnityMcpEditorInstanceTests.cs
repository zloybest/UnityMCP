using System.Reflection;
using NUnit.Framework;
using UnityEngine;

public class UnityMcpEditorInstanceTests
{
    [TestCase(new[] { "Unity.exe", "--virtual-project-clone" }, null, false)]
    [TestCase(new[] { "Unity.exe", "--VIRTUAL-PROJECT-CLONE" }, true, false)]
    [TestCase(new[] { "Unity.exe", "-projectPath", "C:/Project" }, false, false)]
    [TestCase(new[] { "Unity.exe", "-projectPath", "C:/Project" }, true, true)]
    [TestCase(new[] { "Unity.exe", "-projectPath", "C:/Project" }, null, true)]
    public void ShouldRunServerForEditorInstance_ReservesEndpointForMainEditor(
        string[] commandLineArgs,
        bool? isMainEditorFromApi,
        bool expected)
    {
        MethodInfo method = typeof(UnityMCPServer).GetMethod(
            "ShouldRunServerForEditorInstance",
            BindingFlags.Static | BindingFlags.NonPublic);

        Assert.IsNotNull(method);
        bool actual = (bool)method.Invoke(null, new object[] { commandLineArgs, isMainEditorFromApi });
        Assert.AreEqual(expected, actual);
    }

    [TestCase("Assets/Settings/PlayMode/Game.asset", "Assets/Settings/PlayMode/Game.asset", "Game")]
    [TestCase("Game", "Assets/Settings/PlayMode/Game.asset", "Game")]
    public void TryResolvePlayModeConfiguration_ResolvesScenarioByPathOrName(
        string requestedConfig,
        string expectedPath,
        string expectedName)
    {
        MethodInfo method = typeof(UnityMCPServer).GetMethod(
            "TryResolvePlayModeConfiguration",
            BindingFlags.Static | BindingFlags.NonPublic);

        Assert.IsNotNull(method);
        object[] arguments = { requestedConfig, null, null, null };
        bool success = (bool)method.Invoke(null, arguments);

        Assert.IsTrue(success, arguments[3] as string);
        Assert.IsInstanceOf<Object>(arguments[1]);
        Assert.AreEqual(expectedPath, arguments[2]);
        Assert.AreEqual(expectedName, ((Object)arguments[1]).name);
    }

    [Test]
    public void TryResolvePlayModeConfiguration_RejectsNonConfigurationAsset()
    {
        MethodInfo method = typeof(UnityMCPServer).GetMethod(
            "TryResolvePlayModeConfiguration",
            BindingFlags.Static | BindingFlags.NonPublic);

        Assert.IsNotNull(method);
        object[] arguments = { "Packages/com.zloybest.unitymcp/package.json", null, null, null };
        bool success = (bool)method.Invoke(null, arguments);

        Assert.IsFalse(success);
        StringAssert.Contains("not a Play Mode Framework configuration", arguments[3] as string);
    }
}
