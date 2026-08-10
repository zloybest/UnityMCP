using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Reflection;
using System.Text;
using System.Threading;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEditor.SceneManagement;
using UnityEditor.TestTools.TestRunner.Api;
using UnityEngine;
using UnityEngine.SceneManagement;

public static partial class UnityMCPServer
{
    private static void TraverseSceneObjects(Scene scene, bool includeInactive, Func<GameObject, string, bool> visitor)
    {
        GameObject[] roots = scene.GetRootGameObjects();
        for (int i = 0; i < roots.Length; i++)
        {
            if (!TraverseGameObjectRecursive(roots[i], roots[i].name, includeInactive, visitor))
            {
                return;
            }
        }
    }

    private static bool TraverseGameObjectRecursive(GameObject gameObject, string path, bool includeInactive, Func<GameObject, string, bool> visitor)
    {
        if (includeInactive || gameObject.activeInHierarchy)
        {
            if (!visitor(gameObject, path))
            {
                return false;
            }
        }

        Transform transform = gameObject.transform;
        for (int i = 0; i < transform.childCount; i++)
        {
            Transform child = transform.GetChild(i);
            string childPath = $"{path}/{child.name}";
            if (!TraverseGameObjectRecursive(child.gameObject, childPath, includeInactive, visitor))
            {
                return false;
            }
        }

        return true;
    }

    private static void TraversePrefabObjects(GameObject root, bool includeInactive, Func<GameObject, string, bool> visitor)
    {
        if (root == null)
        {
            return;
        }

        TraverseGameObjectRecursive(root, root.name, includeInactive, visitor);
    }

    private static GameObject ResolvePrefabObjectByPath(GameObject prefabRoot, string path, bool includeInactive)
    {
        if (prefabRoot == null || string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        string normalized = path.Trim().Trim('/');
        string[] parts = normalized.Split('/');
        if (parts.Length == 0)
        {
            return null;
        }

        if (parts[0].Equals(prefabRoot.name, StringComparison.OrdinalIgnoreCase))
        {
            if (parts.Length == 1)
            {
                return prefabRoot;
            }

            Transform current = prefabRoot.transform;
            for (int i = 1; i < parts.Length; i++)
            {
                Transform next = FindChildByName(current, parts[i]);
                if (next == null)
                {
                    return null;
                }

                current = next;
            }

            return current.gameObject;
        }

        GameObject found = null;
        TraversePrefabObjects(prefabRoot, includeInactive, (candidate, candidatePath) =>
        {
            if (candidatePath.Equals(normalized, StringComparison.OrdinalIgnoreCase))
            {
                found = candidate;
                return false;
            }

            return true;
        });

        if (found != null)
        {
            return found;
        }

        string last = parts[parts.Length - 1];
        TraversePrefabObjects(prefabRoot, includeInactive, (candidate, _) =>
        {
            if (candidate.name.Equals(last, StringComparison.OrdinalIgnoreCase))
            {
                found = candidate;
                return false;
            }

            return true;
        });

        return found;
    }

    private static Transform FindChildByName(Transform parent, string name)
    {
        if (parent == null || string.IsNullOrEmpty(name))
        {
            return null;
        }

        for (int i = 0; i < parent.childCount; i++)
        {
            Transform child = parent.GetChild(i);
            if (child.name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return child;
            }
        }

        return null;
    }

    private static SimpleUnityMcpResponse WithLoadedPrefabContents(string requestId, string prefabPath, bool saveChanges, Func<GameObject, SimpleUnityMcpResponse> action)
    {
        if (!File.Exists(prefabPath))
        {
            return SimpleUnityMcpResponse.CreateError(requestId, "not_found", $"Prefab file not found: {prefabPath}");
        }

        GameObject root = null;
        try
        {
            root = PrefabUtility.LoadPrefabContents(prefabPath);
            SimpleUnityMcpResponse response = action(root);
            if (saveChanges && response != null && response.success)
            {
                PrefabUtility.SaveAsPrefabAsset(root, prefabPath);
            }

            return response ?? SimpleUnityMcpResponse.CreateError(requestId, "internal_error", "Prefab operation returned no response.");
        }
        catch (Exception ex)
        {
            return SimpleUnityMcpResponse.CreateError(requestId, "internal_error", $"Prefab operation failed: {ex.Message}");
        }
        finally
        {
            if (root != null)
            {
                PrefabUtility.UnloadPrefabContents(root);
            }
        }
    }

    private static GameObject ResolveGameObjectByPath(string path, bool includeInactive)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        Scene scene = SceneManager.GetActiveScene();
        if (!scene.IsValid())
        {
            return null;
        }

        string normalized = path.Trim().Trim('/');
        GameObject direct = GameObject.Find(normalized);
        if (direct != null)
        {
            return direct;
        }

        GameObject found = null;
        TraverseSceneObjects(scene, includeInactive, (candidate, candidatePath) =>
        {
            if (candidatePath.Equals(normalized, StringComparison.OrdinalIgnoreCase))
            {
                found = candidate;
                return false;
            }

            return true;
        });

        if (found != null)
        {
            return found;
        }

        string[] parts = normalized.Split('/');
        string last = parts.Length > 0 ? parts[parts.Length - 1] : normalized;
        TraverseSceneObjects(scene, includeInactive, (candidate, _) =>
        {
            if (candidate.name.Equals(last, StringComparison.OrdinalIgnoreCase))
            {
                found = candidate;
                return false;
            }

            return true;
        });

        return found;
    }

    private static string BuildGameObjectPath(GameObject gameObject)
    {
        if (gameObject == null)
        {
            return string.Empty;
        }

        Stack<string> names = new Stack<string>();
        Transform cursor = gameObject.transform;
        while (cursor != null)
        {
            names.Push(cursor.name);
            cursor = cursor.parent;
        }

        return string.Join("/", names.ToArray());
    }

    private static GameObjectInfoData BuildGameObjectInfoData(GameObject target)
    {
        Component[] components = target.GetComponents<Component>();
        List<string> componentNames = new List<string>(components.Length);
        for (int i = 0; i < components.Length; i++)
        {
            Component component = components[i];
            componentNames.Add(component == null ? "MissingScript" : component.GetType().Name);
        }

        Transform transform = target.transform;
        return new GameObjectInfoData
        {
            path = BuildGameObjectPath(target),
            name = target.name,
            activeSelf = target.activeSelf,
            activeInHierarchy = target.activeInHierarchy,
            tag = target.tag,
            layer = target.layer,
            parentPath = transform.parent == null ? string.Empty : BuildGameObjectPath(transform.parent.gameObject),
            position = ToVector3Data(transform.position),
            localPosition = ToVector3Data(transform.localPosition),
            rotationEuler = ToVector3Data(transform.eulerAngles),
            localRotationEuler = ToVector3Data(transform.localEulerAngles),
            localScale = ToVector3Data(transform.localScale),
            components = componentNames.ToArray()
        };
    }

    private static bool MatchesSearch(GameObject gameObject, string path, string method, string term, Type componentType)
    {
        switch (method)
        {
            case "tag":
                return gameObject.CompareTag(term) ||
                       gameObject.tag.IndexOf(term, StringComparison.OrdinalIgnoreCase) >= 0;
            case "component":
                return componentType != null && gameObject.GetComponent(componentType) != null;
            case "path":
                return path.IndexOf(term, StringComparison.OrdinalIgnoreCase) >= 0;
            case "name":
            default:
                return gameObject.name.IndexOf(term, StringComparison.OrdinalIgnoreCase) >= 0;
        }
    }

    private static Type ResolveComponentType(string typeName)
    {
        if (string.IsNullOrWhiteSpace(typeName))
        {
            return null;
        }

        string trimmed = typeName.Trim();
        Type direct = Type.GetType(trimmed, false);
        if (IsComponentType(direct))
        {
            return direct;
        }

        System.Reflection.Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
        for (int i = 0; i < assemblies.Length; i++)
        {
            Type[] types;
            try
            {
                types = assemblies[i].GetTypes();
            }
            catch (ReflectionTypeLoadException ex)
            {
                types = ex.Types;
            }
            catch
            {
                continue;
            }

            if (types == null)
            {
                continue;
            }

            for (int t = 0; t < types.Length; t++)
            {
                Type candidate = types[t];
                if (!IsComponentType(candidate))
                {
                    continue;
                }

                if (candidate.Name.Equals(trimmed, StringComparison.OrdinalIgnoreCase) ||
                    candidate.FullName.Equals(trimmed, StringComparison.OrdinalIgnoreCase))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    private static bool IsComponentType(Type type)
    {
        return type != null && typeof(Component).IsAssignableFrom(type) && !type.IsAbstract;
    }

    private static bool TrySetMemberValue(Component component, string memberName, string rawValue, out string error)
    {
        BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        Type type = component.GetType();

        PropertyInfo property = type.GetProperty(memberName, flags);
        if (property != null && property.CanWrite)
        {
            if (!TryConvertStringToType(rawValue, property.PropertyType, out object value, out error))
            {
                return false;
            }

            property.SetValue(component, value);
            error = string.Empty;
            return true;
        }

        FieldInfo field = type.GetField(memberName, flags);
        if (field != null)
        {
            if (!TryConvertStringToType(rawValue, field.FieldType, out object value, out error))
            {
                return false;
            }

            field.SetValue(component, value);
            error = string.Empty;
            return true;
        }

        error = $"Member '{memberName}' not found on component '{type.Name}'.";
        return false;
    }

    private static bool TryConvertStringToType(string rawValue, Type targetType, out object converted, out string error)
    {
        converted = null;
        error = string.Empty;

        try
        {
            if (targetType == typeof(string))
            {
                converted = rawValue ?? string.Empty;
                return true;
            }

            if (targetType == typeof(int))
            {
                if (int.TryParse(rawValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out int intValue))
                {
                    converted = intValue;
                    return true;
                }

                error = $"Cannot parse '{rawValue}' as int.";
                return false;
            }

            if (targetType == typeof(float))
            {
                if (float.TryParse(rawValue, NumberStyles.Float, CultureInfo.InvariantCulture, out float floatValue))
                {
                    converted = floatValue;
                    return true;
                }

                error = $"Cannot parse '{rawValue}' as float.";
                return false;
            }

            if (targetType == typeof(double))
            {
                if (double.TryParse(rawValue, NumberStyles.Float, CultureInfo.InvariantCulture, out double doubleValue))
                {
                    converted = doubleValue;
                    return true;
                }

                error = $"Cannot parse '{rawValue}' as double.";
                return false;
            }

            if (targetType == typeof(long))
            {
                if (long.TryParse(rawValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out long longValue))
                {
                    converted = longValue;
                    return true;
                }

                error = $"Cannot parse '{rawValue}' as long.";
                return false;
            }

            if (targetType == typeof(bool))
            {
                if (bool.TryParse(rawValue, out bool boolValue))
                {
                    converted = boolValue;
                    return true;
                }

                if (rawValue == "1")
                {
                    converted = true;
                    return true;
                }

                if (rawValue == "0")
                {
                    converted = false;
                    return true;
                }

                error = $"Cannot parse '{rawValue}' as bool.";
                return false;
            }

            if (targetType == typeof(Vector2))
            {
                if (TryParseVector2(rawValue, out Vector2 vector2))
                {
                    converted = vector2;
                    return true;
                }

                error = $"Cannot parse '{rawValue}' as Vector2. Expected 'x,y'.";
                return false;
            }

            if (targetType == typeof(Vector3))
            {
                if (TryParseVector3(rawValue, out Vector3 vector3))
                {
                    converted = vector3;
                    return true;
                }

                error = $"Cannot parse '{rawValue}' as Vector3. Expected 'x,y,z'.";
                return false;
            }

            if (targetType == typeof(Color))
            {
                if (TryParseColor(rawValue, out Color color))
                {
                    converted = color;
                    return true;
                }

                error = $"Cannot parse '{rawValue}' as Color. Expected 'r,g,b' or 'r,g,b,a'.";
                return false;
            }

            if (targetType.IsEnum)
            {
                if (Enum.TryParse(targetType, rawValue, true, out object enumValue))
                {
                    converted = enumValue;
                    return true;
                }

                error = $"Cannot parse '{rawValue}' as enum {targetType.Name}.";
                return false;
            }

            error = $"Unsupported member type '{targetType.Name}'.";
            return false;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static bool TryParseVector2(string text, out Vector2 value)
    {
        value = default;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        string[] parts = text.Split(',');
        if (parts.Length != 2)
        {
            return false;
        }

        if (!float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float x) ||
            !float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float y))
        {
            return false;
        }

        value = new Vector2(x, y);
        return true;
    }

    private static bool TryParseVector3(string text, out Vector3 value)
    {
        value = default;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        string[] parts = text.Split(',');
        if (parts.Length != 3)
        {
            return false;
        }

        if (!float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float x) ||
            !float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float y) ||
            !float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float z))
        {
            return false;
        }

        value = new Vector3(x, y, z);
        return true;
    }

    private static bool TryParseColor(string text, out Color value)
    {
        value = default;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        string[] parts = text.Split(',');
        if (parts.Length != 3 && parts.Length != 4)
        {
            return false;
        }

        if (!float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float r) ||
            !float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float g) ||
            !float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float b))
        {
            return false;
        }

        float a = 1f;
        if (parts.Length == 4 &&
            !float.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out a))
        {
            return false;
        }

        value = new Color(r, g, b, a);
        return true;
    }

    private static Vector3Data ToVector3Data(Vector3 value)
    {
        return new Vector3Data
        {
            x = value.x,
            y = value.y,
            z = value.z
        };
    }

}
