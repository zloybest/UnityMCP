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
using UnityEngine.EventSystems;
using UnityEngine.SceneManagement;

public static partial class UnityMCPServer
{
    private static SimpleUnityMcpResponse HandlePrefabHierarchy(SimpleUnityMcpRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.prefabPath))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "prefabPath is required.");
        }

        return WithLoadedPrefabContents(
            request.requestId,
            request.prefabPath.Trim(),
            saveChanges: false,
            (root) =>
            {
                int cursor = Mathf.Max(0, request.cursor);
                int pageSize = Mathf.Clamp(
                    request.pageSize > 0 ? request.pageSize : (request.maxCount > 0 ? request.maxCount : 200),
                    1,
                    2000);
                int endExclusive = cursor + pageSize;
                bool includeInactive = request.includeInactive;

                List<HierarchyEntryData> entries = new List<HierarchyEntryData>(Mathf.Min(pageSize, 512));
                bool hasMore = false;
                int matchIndex = 0;
                TraversePrefabObjects(root, includeInactive, (go, path) =>
                {
                    if (matchIndex >= endExclusive)
                    {
                        hasMore = true;
                        return false;
                    }

                    if (matchIndex >= cursor)
                    {
                        entries.Add(new HierarchyEntryData
                        {
                            path = path,
                            name = go.name,
                            activeSelf = go.activeSelf,
                            activeInHierarchy = go.activeInHierarchy,
                            tag = go.tag,
                            layer = go.layer,
                            childCount = go.transform.childCount
                        });
                    }

                    matchIndex++;
                    return true;
                });

                PrefabHierarchyData data = new PrefabHierarchyData
                {
                    prefabPath = request.prefabPath.Trim(),
                    cursor = cursor,
                    pageSize = pageSize,
                    nextCursor = hasMore ? endExclusive.ToString(CultureInfo.InvariantCulture) : string.Empty,
                    returnedCount = entries.Count,
                    totalScanned = hasMore ? -1 : matchIndex,
                    truncated = hasMore,
                    entries = entries.ToArray()
                };

                return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(data));
            });
    }

    private static SimpleUnityMcpResponse HandlePrefabGetGameObject(SimpleUnityMcpRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.prefabPath))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "prefabPath is required.");
        }

        if (string.IsNullOrWhiteSpace(request.targetPath))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "targetPath is required.");
        }

        return WithLoadedPrefabContents(
            request.requestId,
            request.prefabPath.Trim(),
            saveChanges: false,
            (root) =>
            {
                GameObject target = ResolvePrefabObjectByPath(root, request.targetPath.Trim(), request.includeInactive);
                if (target == null)
                {
                    return SimpleUnityMcpResponse.CreateError(request.requestId, "not_found", $"Prefab object not found: {request.targetPath}");
                }

                GameObjectInfoData data = BuildGameObjectInfoData(target);
                return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(data));
            });
    }

    private static SimpleUnityMcpResponse HandlePrefabSetTransform(SimpleUnityMcpRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.prefabPath))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "prefabPath is required.");
        }

        if (string.IsNullOrWhiteSpace(request.targetPath))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "targetPath is required.");
        }

        return WithLoadedPrefabContents(
            request.requestId,
            request.prefabPath.Trim(),
            saveChanges: true,
            (root) =>
            {
                GameObject target = ResolvePrefabObjectByPath(root, request.targetPath.Trim(), request.includeInactive);
                if (target == null)
                {
                    return SimpleUnityMcpResponse.CreateError(request.requestId, "not_found", $"Prefab object not found: {request.targetPath}");
                }

                Transform transform = target.transform;
                bool useWorld = request.worldSpace;

                Vector3 parsedPosition = Vector3.zero;
                if (!string.IsNullOrWhiteSpace(request.position) && !TryParseVector3(request.position, out parsedPosition))
                {
                    return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "Invalid position format. Expected 'x,y,z'.");
                }
                else if (!string.IsNullOrWhiteSpace(request.position))
                {
                    if (useWorld)
                    {
                        transform.position = parsedPosition;
                    }
                    else
                    {
                        transform.localPosition = parsedPosition;
                    }
                }

                Vector3 parsedRotation = Vector3.zero;
                if (!string.IsNullOrWhiteSpace(request.rotation) && !TryParseVector3(request.rotation, out parsedRotation))
                {
                    return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "Invalid rotation format. Expected 'x,y,z'.");
                }
                else if (!string.IsNullOrWhiteSpace(request.rotation))
                {
                    if (useWorld)
                    {
                        transform.eulerAngles = parsedRotation;
                    }
                    else
                    {
                        transform.localEulerAngles = parsedRotation;
                    }
                }

                Vector3 parsedScale = Vector3.one;
                if (!string.IsNullOrWhiteSpace(request.scale) && !TryParseVector3(request.scale, out parsedScale))
                {
                    return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "Invalid scale format. Expected 'x,y,z'.");
                }
                else if (!string.IsNullOrWhiteSpace(request.scale))
                {
                    transform.localScale = parsedScale;
                }

                SetTransformData data = new SetTransformData
                {
                    targetPath = request.targetPath.Trim(),
                    worldSpace = useWorld,
                    position = ToVector3Data(transform.position),
                    localPosition = ToVector3Data(transform.localPosition),
                    rotationEuler = ToVector3Data(transform.eulerAngles),
                    localRotationEuler = ToVector3Data(transform.localEulerAngles),
                    localScale = ToVector3Data(transform.localScale)
                };

                return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(data));
            });
    }

    private static SimpleUnityMcpResponse HandlePrefabManageComponent(SimpleUnityMcpRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.prefabPath))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "prefabPath is required.");
        }

        if (string.IsNullOrWhiteSpace(request.action))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "action is required.");
        }

        if (string.IsNullOrWhiteSpace(request.targetPath))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "targetPath is required.");
        }

        if (string.IsNullOrWhiteSpace(request.componentType))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "componentType is required.");
        }

        return WithLoadedPrefabContents(
            request.requestId,
            request.prefabPath.Trim(),
            saveChanges: true,
            (root) =>
            {
                string action = request.action.Trim().ToLowerInvariant();
                GameObject target = ResolvePrefabObjectByPath(root, request.targetPath.Trim(), request.includeInactive);
                if (target == null)
                {
                    return SimpleUnityMcpResponse.CreateError(request.requestId, "not_found", $"Prefab object not found: {request.targetPath}");
                }

                Type componentType = ResolveComponentType(request.componentType.Trim());
                if (componentType == null)
                {
                    return SimpleUnityMcpResponse.CreateError(request.requestId, "not_found", $"Component type not found: {request.componentType}");
                }

                Component component = target.GetComponent(componentType);
                switch (action)
                {
                    case "add":
                        if (component == null)
                        {
                            if (!CanAddComponentToTarget(target, componentType, out string addValidationError))
                            {
                                return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", addValidationError);
                            }

                            component = target.AddComponent(componentType);
                        }
                        break;
                    case "remove":
                        if (component == null)
                        {
                            return SimpleUnityMcpResponse.CreateError(request.requestId, "not_found", $"Component '{componentType.Name}' not found on target.");
                        }
                        UnityEngine.Object.DestroyImmediate(component);
                        component = null;
                        break;
                    case "set_property":
                        if (component == null)
                        {
                            return SimpleUnityMcpResponse.CreateError(request.requestId, "not_found", $"Component '{componentType.Name}' not found on target.");
                        }
                        if (string.IsNullOrWhiteSpace(request.propertyName))
                        {
                            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "propertyName is required for set_property.");
                        }
                        if (!TrySetMemberValue(component, request.propertyName.Trim(), request.value, out string setError))
                        {
                            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", setError);
                        }
                        break;
                    default:
                        return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", $"Unknown prefab_manage_component action '{request.action}'.");
                }

                ManageComponentData data = new ManageComponentData
                {
                    action = action,
                    targetPath = request.targetPath.Trim(),
                    componentType = componentType.Name,
                    componentPresent = target.GetComponent(componentType) != null
                };

                return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(data));
            });
    }

    private static SimpleUnityMcpResponse HandlePrefabCreateObject(SimpleUnityMcpRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.prefabPath))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "prefabPath is required.");
        }

        if (string.IsNullOrWhiteSpace(request.name))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "name is required.");
        }

        return WithLoadedPrefabContents(
            request.requestId,
            request.prefabPath.Trim(),
            saveChanges: true,
            (root) =>
            {
                GameObject parent = root;
                if (!string.IsNullOrWhiteSpace(request.parentPath))
                {
                    parent = ResolvePrefabObjectByPath(root, request.parentPath.Trim(), includeInactive: true);
                    if (parent == null)
                    {
                        return SimpleUnityMcpResponse.CreateError(request.requestId, "not_found", $"Parent prefab object not found: {request.parentPath}");
                    }
                }

                GameObject createdObject;
                string primitive = request.primitiveType?.Trim();
                bool isEmptyPrimitive = string.IsNullOrWhiteSpace(primitive) ||
                    primitive.Equals("empty", StringComparison.OrdinalIgnoreCase) ||
                    primitive.Equals("none", StringComparison.OrdinalIgnoreCase);
                bool isUiEmptyPrimitive = !string.IsNullOrWhiteSpace(primitive) &&
                    primitive.Equals("uiempty", StringComparison.OrdinalIgnoreCase);
                if (isEmptyPrimitive || isUiEmptyPrimitive)
                {
                    bool createRectTransform = isUiEmptyPrimitive || (parent.transform is RectTransform);
                    createdObject = createRectTransform
                        ? new GameObject(request.name.Trim(), typeof(RectTransform))
                        : new GameObject(request.name.Trim());
                }
                else
                {
                    if (!TryParsePrimitiveType(primitive, out PrimitiveType primitiveType))
                    {
                        return SimpleUnityMcpResponse.CreateError(
                            request.requestId,
                            "validation_error",
                            $"Unsupported primitiveType '{request.primitiveType}'. Allowed: Sphere, Capsule, Cylinder, Cube, Plane, Quad, Empty, UIEmpty.");
                    }

                    createdObject = GameObject.CreatePrimitive(primitiveType);
                    createdObject.name = request.name.Trim();
                }

                createdObject.transform.SetParent(parent.transform, worldPositionStays: false);

                Vector3 parsedPosition;
                if (!string.IsNullOrWhiteSpace(request.position))
                {
                    if (!TryParseVector3(request.position, out parsedPosition))
                    {
                        UnityEngine.Object.DestroyImmediate(createdObject);
                        return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "Invalid position format. Expected 'x,y,z'.");
                    }

                    if (request.worldSpace)
                    {
                        createdObject.transform.position = parsedPosition;
                    }
                    else
                    {
                        createdObject.transform.localPosition = parsedPosition;
                    }
                }

                Vector3 parsedRotation;
                if (!string.IsNullOrWhiteSpace(request.rotation))
                {
                    if (!TryParseVector3(request.rotation, out parsedRotation))
                    {
                        UnityEngine.Object.DestroyImmediate(createdObject);
                        return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "Invalid rotation format. Expected 'x,y,z'.");
                    }

                    if (request.worldSpace)
                    {
                        createdObject.transform.eulerAngles = parsedRotation;
                    }
                    else
                    {
                        createdObject.transform.localEulerAngles = parsedRotation;
                    }
                }

                Vector3 parsedScale;
                if (!string.IsNullOrWhiteSpace(request.scale))
                {
                    if (!TryParseVector3(request.scale, out parsedScale))
                    {
                        UnityEngine.Object.DestroyImmediate(createdObject);
                        return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "Invalid scale format. Expected 'x,y,z'.");
                    }

                    createdObject.transform.localScale = parsedScale;
                }

                string createdPath = BuildGameObjectPath(createdObject);
                PrefabCreateObjectData data = new PrefabCreateObjectData
                {
                    created = true,
                    prefabPath = request.prefabPath.Trim(),
                    createdPath = createdPath,
                    parentPath = BuildGameObjectPath(parent),
                    primitiveType = isUiEmptyPrimitive ? "UIEmpty" : (string.IsNullOrWhiteSpace(primitive) ? "Empty" : primitive)
                };

                return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(data));
            });
    }

    private static SimpleUnityMcpResponse HandlePrefabDeleteObject(SimpleUnityMcpRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.prefabPath))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "prefabPath is required.");
        }

        if (string.IsNullOrWhiteSpace(request.targetPath))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "targetPath is required.");
        }

        return WithLoadedPrefabContents(
            request.requestId,
            request.prefabPath.Trim(),
            saveChanges: true,
            (root) =>
            {
                GameObject target = ResolvePrefabObjectByPath(root, request.targetPath.Trim(), includeInactive: true);
                if (target == null)
                {
                    return SimpleUnityMcpResponse.CreateError(request.requestId, "not_found", $"Prefab object not found: {request.targetPath}");
                }

                if (target == root)
                {
                    return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "Cannot delete prefab root object.");
                }

                string deletedPath = BuildGameObjectPath(target);
                UnityEngine.Object.DestroyImmediate(target);

                PrefabDeleteObjectData data = new PrefabDeleteObjectData
                {
                    deleted = true,
                    prefabPath = request.prefabPath.Trim(),
                    deletedPath = deletedPath
                };

                return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(data));
            });
    }

    private static bool TryParsePrimitiveType(string value, out PrimitiveType primitiveType)
    {
        primitiveType = PrimitiveType.Cube;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        switch (value.Trim().ToLowerInvariant())
        {
            case "sphere":
                primitiveType = PrimitiveType.Sphere;
                return true;
            case "capsule":
                primitiveType = PrimitiveType.Capsule;
                return true;
            case "cylinder":
                primitiveType = PrimitiveType.Cylinder;
                return true;
            case "cube":
                primitiveType = PrimitiveType.Cube;
                return true;
            case "plane":
                primitiveType = PrimitiveType.Plane;
                return true;
            case "quad":
                primitiveType = PrimitiveType.Quad;
                return true;
            default:
                return false;
        }
    }

}
