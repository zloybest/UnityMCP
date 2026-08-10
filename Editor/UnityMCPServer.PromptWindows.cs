using System;
using UnityEditor;
using UnityEngine;

internal sealed class UnityMCPTextPromptWindow : EditorWindow
{
    private string editorPrefsKey = string.Empty;
    private string currentValue = string.Empty;
    private string header = "Edit Value";
    private string hint = string.Empty;

    public static void Open(string prefsKey, string title, string hintText)
    {
        UnityMCPTextPromptWindow window = GetWindow<UnityMCPTextPromptWindow>(utility: true, title: title, focus: true);
        window.minSize = new Vector2(520f, 120f);
        window.editorPrefsKey = prefsKey ?? string.Empty;
        window.hint = hintText ?? string.Empty;
        window.header = title ?? "Edit Value";
        window.currentValue = EditorPrefs.GetString(window.editorPrefsKey, string.Empty);
        window.Show();
    }

    private void OnGUI()
    {
        EditorGUILayout.LabelField(header, EditorStyles.boldLabel);
        if (!string.IsNullOrWhiteSpace(hint))
        {
            EditorGUILayout.HelpBox(hint, MessageType.Info);
        }

        EditorGUILayout.LabelField("Value");
        GUI.SetNextControlName("UnityMcpTextPromptField");
        currentValue = EditorGUILayout.TextField(currentValue ?? string.Empty);

        EditorGUILayout.Space(8f);
        EditorGUILayout.BeginHorizontal();
        if (GUILayout.Button("Save"))
        {
            EditorPrefs.SetString(editorPrefsKey, (currentValue ?? string.Empty).Trim());
            Close();
        }

        if (GUILayout.Button("Cancel"))
        {
            Close();
        }

        EditorGUILayout.EndHorizontal();
    }
}

internal sealed class UnityMCPTokenPromptWindow : EditorWindow
{
    private string editorPrefsKey = string.Empty;
    private string tokenValue = string.Empty;

    public static void Open(string prefsKey, string title)
    {
        UnityMCPTokenPromptWindow window = GetWindow<UnityMCPTokenPromptWindow>(utility: true, title: title, focus: true);
        window.minSize = new Vector2(520f, 120f);
        window.editorPrefsKey = prefsKey ?? string.Empty;
        window.tokenValue = EditorPrefs.GetString(window.editorPrefsKey, string.Empty);
        window.Show();
    }

    private void OnGUI()
    {
        EditorGUILayout.LabelField("Auth Token", EditorStyles.boldLabel);
        EditorGUILayout.HelpBox("Token is stored in EditorPrefs and used only for local in-house MCP requests.", MessageType.Info);
        tokenValue = EditorGUILayout.PasswordField(tokenValue ?? string.Empty);

        EditorGUILayout.Space(8f);
        EditorGUILayout.BeginHorizontal();
        if (GUILayout.Button("Save"))
        {
            string trimmed = (tokenValue ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(trimmed))
            {
                EditorPrefs.DeleteKey(editorPrefsKey);
            }
            else
            {
                EditorPrefs.SetString(editorPrefsKey, trimmed);
            }

            Close();
        }

        if (GUILayout.Button("Cancel"))
        {
            Close();
        }

        EditorGUILayout.EndHorizontal();
    }
}
