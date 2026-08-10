using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using UnityEditor;
using UnityEngine;

public static partial class UnityMCPServer
{
    private const double BrokerHealthCheckSeconds = 2.0d;

    private static double nextBrokerHealthCheckTime;

    private static bool ShouldUseReloadSafeBroker()
    {
        return Application.platform == RuntimePlatform.WindowsEditor;
    }

    private static void PublishBrokerBackendPort(int port)
    {
        if (!ShouldUseReloadSafeBroker())
        {
            return;
        }

        string stateFile = GetBrokerStateFilePath();
        Directory.CreateDirectory(Path.GetDirectoryName(stateFile));
        string temporaryFile = stateFile + ".tmp";
        File.WriteAllText(temporaryFile, port.ToString(CultureInfo.InvariantCulture));

        if (File.Exists(stateFile))
        {
            File.Replace(temporaryFile, stateFile, null);
        }
        else
        {
            File.Move(temporaryFile, stateFile);
        }
    }

    private static void ClearBrokerBackendPort()
    {
        if (!ShouldUseReloadSafeBroker())
        {
            return;
        }

        try
        {
            string stateFile = GetBrokerStateFilePath();
            if (File.Exists(stateFile))
            {
                File.Delete(stateFile);
            }
        }
        catch (Exception ex)
        {
            UnityEngine.Debug.LogWarning($"[UnityMCP] Failed to clear broker backend state: {ex.Message}");
        }
    }

    private static void EnsureBrokerRunning(int publicPort, bool force)
    {
        if (!ShouldUseReloadSafeBroker())
        {
            return;
        }

        double now = EditorApplication.timeSinceStartup;
        if (!force && now < nextBrokerHealthCheckTime)
        {
            return;
        }

        nextBrokerHealthCheckTime = now + BrokerHealthCheckSeconds;
        string pidFile = GetBrokerPidFilePath();
        if (TryReadRunningProcess(pidFile))
        {
            return;
        }

        try
        {
            string scriptPath = GetBrokerScriptPath();
            if (!File.Exists(scriptPath))
            {
                throw new FileNotFoundException("Broker script was not found.", scriptPath);
            }

            int parentPid = Process.GetCurrentProcess().Id;
            ProcessStartInfo startInfo = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments =
                    $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{scriptPath}\" " +
                    $"-PublicPort {publicPort} -StateFile \"{GetBrokerStateFilePath()}\" " +
                    $"-PidFile \"{pidFile}\" -ParentPid {parentPid}",
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };

            Process broker = Process.Start(startInfo);
            if (broker == null)
            {
                throw new InvalidOperationException("PowerShell did not return a broker process.");
            }

            UnityEngine.Debug.Log($"[UnityMCP] Started reload-safe endpoint broker (PID {broker.Id}) on 127.0.0.1:{publicPort}.");
        }
        catch (Exception ex)
        {
            UnityEngine.Debug.LogWarning($"[UnityMCP] Failed to start reload-safe endpoint broker: {ex.Message}");
        }
    }

    private static bool TryReadRunningProcess(string pidFile)
    {
        try
        {
            if (!File.Exists(pidFile))
            {
                return false;
            }

            string text = File.ReadAllText(pidFile).Trim();
            if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int pid))
            {
                return false;
            }

            Process process = Process.GetProcessById(pid);
            return !process.HasExited &&
                   (string.Equals(process.ProcessName, "powershell", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(process.ProcessName, "pwsh", StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return false;
        }
    }

    private static string GetBrokerStateDirectory()
    {
        return Path.GetFullPath(Path.Combine(Application.dataPath, "..", "Library", "UnityMCP"));
    }

    private static string GetBrokerScriptPath()
    {
        UnityEditor.PackageManager.PackageInfo packageInfo =
            UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(UnityMCPServer).Assembly);
        if (packageInfo == null || string.IsNullOrWhiteSpace(packageInfo.resolvedPath))
        {
            throw new InvalidOperationException("Could not resolve the UnityMCP package directory.");
        }

        return Path.Combine(packageInfo.resolvedPath, "Editor", "UnityMcpBroker.ps1");
    }

    private static string GetBrokerStateFilePath()
    {
        int parentPid = Process.GetCurrentProcess().Id;
        return Path.Combine(GetBrokerStateDirectory(), $"backend-{parentPid}.port");
    }

    private static string GetBrokerPidFilePath()
    {
        int parentPid = Process.GetCurrentProcess().Id;
        return Path.Combine(GetBrokerStateDirectory(), $"broker-{parentPid}.pid");
    }
}
