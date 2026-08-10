using System.IO;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor.PackageManager;

public sealed class UnityMcpPortabilityTests
{
    private static string PackageRoot
    {
        get
        {
            PackageInfo packageInfo = PackageInfo.FindForAssembly(typeof(UnityMCPServer).Assembly);
            Assert.IsNotNull(packageInfo, "UnityMCP package information is unavailable.");
            Assert.IsFalse(string.IsNullOrWhiteSpace(packageInfo.resolvedPath));
            return packageInfo.resolvedPath;
        }
    }

    [TestCase(1, true)]
    [TestCase(8090, true)]
    [TestCase(65535, true)]
    [TestCase(0, false)]
    [TestCase(65536, false)]
    public void ProjectSettings_PortValidation_IsBounded(int port, bool expected)
    {
        Assert.AreEqual(expected, UnityMCPProjectSettings.IsValidPort(port));
    }

    [Test]
    public void PackageManifest_DefinesPortableEditorDependencies()
    {
        string manifestPath = Path.Combine(PackageRoot, "package.json");
        Assert.IsTrue(File.Exists(manifestPath), "UnityMCP package.json is missing.");

        JObject manifest = JObject.Parse(File.ReadAllText(manifestPath));
        Assert.AreEqual("com.zloybest.unitymcp", manifest.Value<string>("name"));
        Assert.IsNotNull(manifest["dependencies"]?["com.unity.inputsystem"]);
        Assert.IsNotNull(manifest["dependencies"]?["com.unity.nuget.newtonsoft-json"]);
        Assert.IsNotNull(manifest["dependencies"]?["com.unity.test-framework"]);
        Assert.IsTrue(File.Exists(Path.Combine(PackageRoot, "Editor", "UnityMCP.Editor.asmdef")));
        Assert.IsTrue(File.Exists(Path.Combine(PackageRoot, "Editor", "UnityMcpBroker.ps1")));
    }

    [Test]
    public void OptionalIntegrations_DoNotUseCompileTimeGameTypes()
    {
        string editorRoot = Path.Combine(PackageRoot, "Editor");
        string netcodeSource = File.ReadAllText(Path.Combine(editorRoot, "UnityMCPServer.Commands.Netcode.cs"));
        string iterationSource = File.ReadAllText(Path.Combine(editorRoot, "UnityMCPServer.Commands.IterationAndPrefabAssets.cs"));

        StringAssert.DoesNotContain("using Unity.Netcode", netcodeSource);
        StringAssert.DoesNotContain("typeof(GameManager)", netcodeSource);
        StringAssert.DoesNotContain("FindFirstObjectByType<DevToolsManager>", iterationSource);
        StringAssert.DoesNotContain("FindFirstObjectByType<DevToolsBalancePanel>", iterationSource);
    }
}
