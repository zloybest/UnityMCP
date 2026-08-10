using System;
using UnityEditor;
using UnityEngine;

public sealed class UnityMCPControlWindow : EditorWindow
{
    private Vector2 scrollPosition;

    [MenuItem("Tools/Unity MCP/Control Window")]
    public static void Open()
    {
        UnityMCPControlWindow window = GetWindow<UnityMCPControlWindow>("Unity MCP");
        window.minSize = new Vector2(520f, 520f);
        window.Show();
    }

    private void OnEnable()
    {
        titleContent = new GUIContent("Unity MCP");
    }

    private void OnGUI()
    {
        UnityMCPServer.UnityMcpStatusSnapshot status = UnityMCPServer.GetStatusSnapshot();
        scrollPosition = EditorGUILayout.BeginScrollView(scrollPosition);

        DrawServerSection(status);
        EditorGUILayout.Space(8f);
        DrawAuthSection(status);
        EditorGUILayout.Space(8f);
        DrawJournalSection(status);
        EditorGUILayout.Space(8f);
        DrawMutationSection(status);

        EditorGUILayout.EndScrollView();
    }

    private static void DrawServerSection(UnityMCPServer.UnityMcpStatusSnapshot status)
    {
        EditorGUILayout.LabelField("Server", EditorStyles.boldLabel);
        EditorGUILayout.LabelField("State", status.isRunning ? "Running" : "Stopped");
        EditorGUILayout.LabelField("Endpoint", string.IsNullOrWhiteSpace(status.endpoint) ? "n/a" : status.endpoint);
        EditorGUILayout.LabelField("Editor Instance", status.isMainEditorInstance ? "Main" : "Additional (MPM)");
        EditorGUILayout.LabelField("Active Test Job", string.IsNullOrWhiteSpace(status.activeTestJobId) ? "none" : status.activeTestJobId);

        if (!status.isMainEditorInstance)
        {
            EditorGUILayout.HelpBox(
                "UnityMCP runs only in the main Editor so MPM additional Editors cannot capture its port.",
                MessageType.Info);
        }

        UnityMCPProjectSettings settings = UnityMCPProjectSettings.instance;
        EditorGUI.BeginChangeCheck();
        bool autoStart = EditorGUILayout.Toggle("Auto Start", settings.AutoStart);
        int port = EditorGUILayout.IntField("Port", settings.Port);
        if (EditorGUI.EndChangeCheck())
        {
            settings.SetServerSettings(autoStart, port);
        }

        if (status.isRunning &&
            !status.endpoint.EndsWith($":{settings.Port}/", StringComparison.OrdinalIgnoreCase))
        {
            EditorGUILayout.HelpBox("Restart the server to apply the new port.", MessageType.Info);
        }

        EditorGUILayout.BeginHorizontal();
        EditorGUI.BeginDisabledGroup(!status.isMainEditorInstance);
        if (GUILayout.Button("Start"))
        {
            UnityMCPServer.Start();
        }

        if (GUILayout.Button("Stop"))
        {
            UnityMCPServer.Stop();
        }

        if (GUILayout.Button("Restart"))
        {
            UnityMCPServer.Stop();
            UnityMCPServer.Start();
        }

        if (GUILayout.Button("Log Status"))
        {
            UnityMCPServer.LogStatus();
        }
        EditorGUI.EndDisabledGroup();

        EditorGUILayout.EndHorizontal();
    }

    private static void DrawAuthSection(UnityMCPServer.UnityMcpStatusSnapshot status)
    {
        EditorGUILayout.LabelField("Auth", EditorStyles.boldLabel);
        EditorGUILayout.LabelField("Configured", status.authTokenConfigured ? "Yes" : "No");

        EditorGUILayout.BeginHorizontal();
        if (GUILayout.Button("Set (Prompt)"))
        {
            UnityMCPServer.SetAuthTokenFromPrompt();
        }

        if (GUILayout.Button("Set (Clipboard)"))
        {
            UnityMCPServer.SetAuthTokenFromClipboard();
        }

        if (GUILayout.Button("Clear"))
        {
            UnityMCPServer.ClearAuthToken();
        }

        if (GUILayout.Button("Log Status"))
        {
            UnityMCPServer.LogAuthStatus();
        }

        EditorGUILayout.EndHorizontal();
    }

    private static void DrawJournalSection(UnityMCPServer.UnityMcpStatusSnapshot status)
    {
        EditorGUILayout.LabelField("Journal", EditorStyles.boldLabel);
        EditorGUILayout.LabelField("Enabled", status.journalEnabled ? "Yes" : "No");
        EditorGUILayout.LabelField("Path", string.IsNullOrWhiteSpace(status.journalFilePath) ? "n/a" : status.journalFilePath);
        EditorGUILayout.LabelField("Size", status.journalFileSizeBytes < 0 ? "unknown" : FormatBytes(status.journalFileSizeBytes));
        EditorGUILayout.LabelField("Max Size", FormatBytes(status.journalMaxBytes));
        EditorGUILayout.LabelField("Rotate Daily", status.journalRotateDaily ? "Yes" : "No");

        EditorGUILayout.BeginHorizontal();
        if (GUILayout.Button("Enable"))
        {
            UnityMCPServer.EnableJournal();
        }

        if (GUILayout.Button("Disable"))
        {
            UnityMCPServer.DisableJournal();
        }

        if (GUILayout.Button("Log Status"))
        {
            UnityMCPServer.LogJournalStatus();
        }

        EditorGUILayout.EndHorizontal();

        EditorGUILayout.BeginHorizontal();
        if (GUILayout.Button("Set 5 MB"))
        {
            UnityMCPServer.SetJournalRotation5Mb();
        }

        if (GUILayout.Button("Set 20 MB"))
        {
            UnityMCPServer.SetJournalRotation20Mb();
        }

        if (GUILayout.Button("Toggle Daily"))
        {
            UnityMCPServer.ToggleJournalDailyRotation();
        }

        EditorGUILayout.EndHorizontal();
    }

    private static void DrawMutationSection(UnityMCPServer.UnityMcpStatusSnapshot status)
    {
        EditorGUILayout.LabelField("Mutation Policy", EditorStyles.boldLabel);
        EditorGUILayout.LabelField("Policy", string.IsNullOrWhiteSpace(status.mutationPolicy) ? "unknown" : status.mutationPolicy);
        string allowlist = status.confirmWriteAllowlist == null || status.confirmWriteAllowlist.Length == 0
            ? "empty"
            : string.Join(", ", status.confirmWriteAllowlist);
        EditorGUILayout.LabelField("Allowlist", allowlist);

        EditorGUILayout.BeginHorizontal();
        if (GUILayout.Button("Allow All"))
        {
            UnityMCPServer.SetMutationPolicyAllowAll();
        }

        if (GUILayout.Button("Read Only"))
        {
            UnityMCPServer.SetMutationPolicyReadOnly();
        }

        if (GUILayout.Button("Confirm Write"))
        {
            UnityMCPServer.SetMutationPolicyConfirmWrite();
        }

        if (GUILayout.Button("Log Status"))
        {
            UnityMCPServer.LogMutationPolicyStatus();
        }

        EditorGUILayout.EndHorizontal();

        EditorGUILayout.BeginHorizontal();
        if (GUILayout.Button("Allowlist Prompt"))
        {
            UnityMCPServer.SetConfirmWriteAllowlistFromPrompt();
        }

        if (GUILayout.Button("Allowlist Clipboard"))
        {
            UnityMCPServer.SetConfirmWriteAllowlistFromClipboard();
        }

        if (GUILayout.Button("Allowlist Clear"))
        {
            UnityMCPServer.ClearConfirmWriteAllowlist();
        }

        EditorGUILayout.EndHorizontal();
    }

    private static string FormatBytes(long value)
    {
        if (value < 1024)
        {
            return $"{value} B";
        }

        if (value < 1024 * 1024)
        {
            return $"{(value / 1024f):0.##} KB";
        }

        if (value < 1024L * 1024L * 1024L)
        {
            return $"{(value / (1024f * 1024f)):0.##} MB";
        }

        return $"{(value / (1024f * 1024f * 1024f)):0.##} GB";
    }
}
