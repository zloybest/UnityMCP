using UnityEditor;
using UnityEngine;

[FilePath("ProjectSettings/UnityMCPSettings.asset", FilePathAttribute.Location.ProjectFolder)]
public sealed class UnityMCPProjectSettings : ScriptableSingleton<UnityMCPProjectSettings>
{
    public const int DefaultPort = 8090;

    [SerializeField] private bool autoStart = true;
    [SerializeField] private int port = DefaultPort;

    public bool AutoStart => autoStart;
    public int Port => IsValidPort(port) ? port : DefaultPort;

    public void SetServerSettings(bool shouldAutoStart, int requestedPort)
    {
        autoStart = shouldAutoStart;
        port = Mathf.Clamp(requestedPort, 1, 65535);
        Save(true);
    }

    public static bool IsValidPort(int value)
    {
        return value >= 1 && value <= 65535;
    }
}
