using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEditor;
using UnityEngine;

public static partial class UnityMCPServer
{
    private const BindingFlags OptionalInstanceFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const BindingFlags OptionalStaticFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private const string PlayModeManagerTypeName = "Unity.PlayMode.Editor.PlayModeManager, UnityEditor.PlayModeModule";
    private const string PlayModeConfigurationTypeName = "Unity.PlayMode.Editor.PlayModeConfiguration, UnityEditor.PlayModeModule";

    private static Type ResolveOptionalType(params string[] typeNames)
    {
        if (typeNames == null)
        {
            return null;
        }

        Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
        for (int nameIndex = 0; nameIndex < typeNames.Length; nameIndex++)
        {
            string typeName = typeNames[nameIndex];
            if (string.IsNullOrWhiteSpace(typeName))
            {
                continue;
            }

            Type resolved = Type.GetType(typeName, throwOnError: false);
            if (resolved != null)
            {
                return resolved;
            }

            string fullName = typeName.Split(',')[0].Trim();
            for (int assemblyIndex = 0; assemblyIndex < assemblies.Length; assemblyIndex++)
            {
                resolved = assemblies[assemblyIndex].GetType(fullName, throwOnError: false);
                if (resolved != null)
                {
                    return resolved;
                }
            }
        }

        return null;
    }

    private static object GetOptionalStaticMember(Type type, string memberName)
    {
        if (type == null || string.IsNullOrWhiteSpace(memberName))
        {
            return null;
        }

        PropertyInfo property = type.GetProperty(memberName, OptionalStaticFlags);
        if (property != null)
        {
            return property.GetValue(null);
        }

        FieldInfo field = type.GetField(memberName, OptionalStaticFlags);
        return field?.GetValue(null);
    }

    private static object GetOptionalMember(object target, string memberName)
    {
        if (target == null || string.IsNullOrWhiteSpace(memberName))
        {
            return null;
        }

        Type type = target.GetType();
        PropertyInfo property = type.GetProperty(memberName, OptionalInstanceFlags);
        if (property != null)
        {
            return property.GetValue(target);
        }

        FieldInfo field = type.GetField(memberName, OptionalInstanceFlags);
        return field?.GetValue(target);
    }

    private static bool TrySetOptionalMember(object target, string memberName, object value)
    {
        if (target == null || string.IsNullOrWhiteSpace(memberName))
        {
            return false;
        }

        Type type = target.GetType();
        PropertyInfo property = type.GetProperty(memberName, OptionalInstanceFlags);
        if (property != null && property.CanWrite)
        {
            property.SetValue(target, value);
            return true;
        }

        FieldInfo field = type.GetField(memberName, OptionalInstanceFlags);
        if (field == null)
        {
            return false;
        }

        field.SetValue(target, value);
        return true;
    }

    private static bool TryInvokeOptionalMethod(object target, string methodName, object[] arguments, out object result, out Exception error)
    {
        result = null;
        error = null;
        if (target == null || string.IsNullOrWhiteSpace(methodName))
        {
            return false;
        }

        object[] args = arguments ?? Array.Empty<object>();
        MethodInfo[] methods = target.GetType().GetMethods(OptionalInstanceFlags);
        for (int i = 0; i < methods.Length; i++)
        {
            MethodInfo method = methods[i];
            if (!string.Equals(method.Name, methodName, StringComparison.Ordinal) || method.GetParameters().Length != args.Length)
            {
                continue;
            }

            try
            {
                result = method.Invoke(target, args);
                return true;
            }
            catch (TargetInvocationException ex)
            {
                error = ex.InnerException ?? ex;
                return true;
            }
            catch (Exception ex)
            {
                error = ex;
                return true;
            }
        }

        return false;
    }

    private static UnityEngine.Object FindOptionalSceneObject(Type type)
    {
        if (type == null || !typeof(UnityEngine.Object).IsAssignableFrom(type))
        {
            return null;
        }

        UnityEngine.Object[] candidates = Resources.FindObjectsOfTypeAll(type);
        for (int i = 0; i < candidates.Length; i++)
        {
            if (candidates[i] is Component component && component.gameObject.scene.IsValid())
            {
                return candidates[i];
            }
        }

        return null;
    }

    private static bool ReadOptionalBool(object target, string memberName)
    {
        object value = GetOptionalMember(target, memberName);
        return value != null && Convert.ToBoolean(value);
    }

    private static ulong ReadOptionalUInt64(object target, string memberName)
    {
        object value = GetOptionalMember(target, memberName);
        return value == null ? 0UL : Convert.ToUInt64(value);
    }

    private static bool TryStartPlayModeConfiguration(
        string requestedConfig,
        out string resolvedPath,
        out string resolvedName,
        out string error)
    {
        resolvedPath = string.Empty;
        resolvedName = string.Empty;
        error = string.Empty;

        if (!TryResolvePlayModeConfiguration(
                requestedConfig,
                out UnityEngine.Object configuration,
                out resolvedPath,
                out error))
        {
            return false;
        }

        resolvedName = configuration.name;
        if (!TryGetPlayModeManager(out object manager, out error))
        {
            return false;
        }

        PropertyInfo activeConfigProperty = manager.GetType().GetProperty("ActivePlayModeConfig", OptionalInstanceFlags);
        if (activeConfigProperty == null || !activeConfigProperty.CanWrite)
        {
            error = "The installed Unity editor does not expose a writable Play Mode Framework configuration.";
            return false;
        }

        try
        {
            activeConfigProperty.SetValue(manager, configuration);
        }
        catch (Exception ex)
        {
            error = $"Failed to select play mode configuration '{resolvedPath}': {UnwrapReflectionException(ex).Message}";
            return false;
        }

        if (!TryInvokeOptionalMethod(manager, "Start", Array.Empty<object>(), out _, out Exception startError))
        {
            error = "The installed Unity editor does not expose PlayModeManager.Start().";
            return false;
        }

        if (startError != null)
        {
            error = $"Failed to start play mode configuration '{resolvedPath}': {startError.Message}";
            return false;
        }

        return true;
    }

    private static bool TryStopPlayModeConfiguration(out bool handled, out string error)
    {
        handled = false;
        error = string.Empty;
        if (!TryGetPlayModeManager(out object manager, out _))
        {
            return true;
        }

        object currentState = GetOptionalMember(manager, "CurrentState");
        if (currentState == null ||
            string.Equals(currentState.ToString(), "NotRunning", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!TryInvokeOptionalMethod(manager, "Stop", Array.Empty<object>(), out _, out Exception stopError))
        {
            error = "The installed Unity editor does not expose PlayModeManager.Stop().";
            return false;
        }

        if (stopError != null)
        {
            error = $"Failed to stop the active Play Mode Framework configuration: {stopError.Message}";
            return false;
        }

        handled = true;
        return true;
    }

    private static bool TryResolvePlayModeConfiguration(
        string requestedConfig,
        out UnityEngine.Object configuration,
        out string resolvedPath,
        out string error)
    {
        configuration = null;
        resolvedPath = string.Empty;
        error = string.Empty;

        Type configurationType = ResolveOptionalType(PlayModeConfigurationTypeName);
        if (configurationType == null)
        {
            error = "Play Mode Framework is unavailable in the installed Unity editor.";
            return false;
        }

        string requested = requestedConfig?.Trim().Replace('\\', '/');
        if (string.IsNullOrWhiteSpace(requested))
        {
            error = "playModeConfig cannot be empty.";
            return false;
        }

        if (requested.Contains("/") || requested.EndsWith(".asset", StringComparison.OrdinalIgnoreCase))
        {
            configuration = AssetDatabase.LoadMainAssetAtPath(requested);
            resolvedPath = requested;
        }
        else
        {
            List<UnityEngine.Object> exactMatches = new List<UnityEngine.Object>();
            string[] guids = AssetDatabase.FindAssets(requested, new[] { "Assets" });
            for (int i = 0; i < guids.Length; i++)
            {
                string candidatePath = AssetDatabase.GUIDToAssetPath(guids[i]);
                UnityEngine.Object candidate = AssetDatabase.LoadMainAssetAtPath(candidatePath);
                if (candidate != null &&
                    configurationType.IsInstanceOfType(candidate) &&
                    string.Equals(candidate.name, requested, StringComparison.OrdinalIgnoreCase))
                {
                    exactMatches.Add(candidate);
                }
            }

            if (exactMatches.Count > 1)
            {
                error = $"Multiple Play Mode Framework configurations are named '{requested}'. Pass an exact asset path.";
                return false;
            }

            if (exactMatches.Count == 1)
            {
                configuration = exactMatches[0];
                resolvedPath = AssetDatabase.GetAssetPath(configuration);
            }
        }

        if (configuration == null)
        {
            error = $"Play Mode Framework configuration was not found: '{requested}'.";
            return false;
        }

        if (!configurationType.IsInstanceOfType(configuration))
        {
            error = $"Asset '{resolvedPath}' is not a Play Mode Framework configuration.";
            configuration = null;
            return false;
        }

        return true;
    }

    private static bool TryGetPlayModeManager(out object manager, out string error)
    {
        manager = null;
        error = string.Empty;

        Type managerType = ResolveOptionalType(PlayModeManagerTypeName);
        Type singletonType = managerType?.BaseType;
        PropertyInfo instanceProperty = singletonType?.GetProperty("instance", OptionalStaticFlags);
        if (managerType == null || instanceProperty == null)
        {
            error = "Play Mode Framework manager is unavailable in the installed Unity editor.";
            return false;
        }

        try
        {
            manager = instanceProperty.GetValue(null);
        }
        catch (Exception ex)
        {
            error = $"Failed to access the Play Mode Framework manager: {UnwrapReflectionException(ex).Message}";
            return false;
        }

        if (manager == null)
        {
            error = "Play Mode Framework manager is not initialized.";
            return false;
        }

        return true;
    }

    private static Exception UnwrapReflectionException(Exception exception)
    {
        return exception is TargetInvocationException invocationException && invocationException.InnerException != null
            ? invocationException.InnerException
            : exception;
    }
}
