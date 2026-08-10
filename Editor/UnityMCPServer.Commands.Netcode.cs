using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using UnityEditor;
using UnityEngine;

public static partial class UnityMCPServer
{
    private const string NetworkManagerTypeName = "Unity.Netcode.NetworkManager";

    private static SimpleUnityMcpResponse HandleNetStartHost(SimpleUnityMcpRequest request)
    {
        if (!EditorApplication.isPlaying)
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "net_start_host requires Play mode.");
        }

        object networkManager = GetOptionalNetworkManager();
        if (networkManager != null && ReadOptionalBool(networkManager, "IsListening"))
        {
            return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(BuildNetActionData("start_host", false, "NetworkManager is already listening.")));
        }

        object sessionManager = GetOptionalSessionManager();
        if (sessionManager != null && TryInvokeOptionalMethod(sessionManager, "OnButtonClickHostSession", Array.Empty<object>(), out _, out Exception sessionError))
        {
            if (sessionError != null)
            {
                return SimpleUnityMcpResponse.CreateError(request.requestId, "internal_error", $"Failed to request host start: {sessionError.Message}");
            }

            return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(BuildNetActionData("start_host", true, "Host start requested through the project's optional session manager.")));
        }

        return InvokeNetworkStart(request, networkManager, "StartHost", "start_host", "Host start requested through NetworkManager.");
    }

    private static SimpleUnityMcpResponse HandleNetStartClient(SimpleUnityMcpRequest request)
    {
        if (!EditorApplication.isPlaying)
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "net_start_client requires Play mode.");
        }

        object networkManager = GetOptionalNetworkManager();
        if (networkManager != null && ReadOptionalBool(networkManager, "IsListening"))
        {
            return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(BuildNetActionData("start_client", false, "NetworkManager is already listening.")));
        }

        object sessionManager = GetOptionalSessionManager();
        if (sessionManager != null)
        {
            string methodName = string.IsNullOrWhiteSpace(request.joinCode)
                ? "OnButtonClickClientSession"
                : "OnButtonClickClientSessionWithCode";
            object[] arguments = string.IsNullOrWhiteSpace(request.joinCode)
                ? Array.Empty<object>()
                : new object[] { request.joinCode.Trim() };
            if (TryInvokeOptionalMethod(sessionManager, methodName, arguments, out _, out Exception sessionError))
            {
                if (sessionError != null)
                {
                    return SimpleUnityMcpResponse.CreateError(request.requestId, "internal_error", $"Failed to request client start: {sessionError.Message}");
                }

                return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(BuildNetActionData("start_client", true, "Client start requested through the project's optional session manager.")));
            }
        }

        if (!string.IsNullOrWhiteSpace(request.joinCode))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "validation_error", "joinCode requires a project session-manager integration; the generic NetworkManager fallback cannot configure relay join codes.");
        }

        return InvokeNetworkStart(request, networkManager, "StartClient", "start_client", "Client start requested through NetworkManager.");
    }

    private static SimpleUnityMcpResponse InvokeNetworkStart(SimpleUnityMcpRequest request, object networkManager, string methodName, string action, string note)
    {
        if (networkManager == null)
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "not_found", "Unity Netcode NetworkManager was not found. Install Netcode for GameObjects or provide a compatible project session manager.");
        }

        if (!TryInvokeOptionalMethod(networkManager, methodName, Array.Empty<object>(), out object result, out Exception error))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "not_found", $"NetworkManager.{methodName} was not found.");
        }

        if (error != null)
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "internal_error", $"Network start failed: {error.Message}");
        }

        bool requested = !(result is bool boolResult) || boolResult;
        return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(BuildNetActionData(action, requested, note)));
    }

    private static SimpleUnityMcpResponse HandleNetShutdown(SimpleUnityMcpRequest request)
    {
        object networkManager = GetOptionalNetworkManager();
        if (!EditorApplication.isPlaying || networkManager == null || !ReadOptionalBool(networkManager, "IsListening"))
        {
            return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(BuildNetActionData("shutdown", false, "Network is not listening.")));
        }

        if (!TryInvokeOptionalMethod(networkManager, "Shutdown", Array.Empty<object>(), out _, out Exception error))
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "not_found", "NetworkManager.Shutdown was not found.");
        }

        if (error != null)
        {
            return SimpleUnityMcpResponse.CreateError(request.requestId, "internal_error", $"Failed to shutdown network session: {error.Message}");
        }

        return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(BuildNetActionData("shutdown", true, "Network shutdown requested.")));
    }

    private static SimpleUnityMcpResponse HandleNetStatus(SimpleUnityMcpRequest request)
    {
        return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(BuildNetStatusData()));
    }

    private static SimpleUnityMcpResponse HandleNetListSpawnedObjects(SimpleUnityMcpRequest request)
    {
        object networkManager = GetOptionalNetworkManager();
        object spawnManager = GetOptionalMember(networkManager, "SpawnManager");
        IEnumerable spawnedObjects = GetOptionalMember(spawnManager, "SpawnedObjectsList") as IEnumerable;
        if (networkManager == null || !ReadOptionalBool(networkManager, "IsListening") || spawnedObjects == null)
        {
            NetSpawnedObjectsData emptyData = new NetSpawnedObjectsData
            {
                totalCount = 0,
                returnedCount = 0,
                truncated = false,
                entries = Array.Empty<SpawnedNetworkObjectEntryData>()
            };
            return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(emptyData));
        }

        int maxCount = Mathf.Clamp(request.maxCount <= 0 ? 200 : request.maxCount, 1, 2000);
        List<SpawnedNetworkObjectEntryData> entries = new List<SpawnedNetworkObjectEntryData>(Mathf.Min(maxCount, 512));
        int totalCount = 0;
        foreach (object networkObject in spawnedObjects)
        {
            if (networkObject == null)
            {
                continue;
            }

            totalCount++;
            if (entries.Count >= maxCount)
            {
                continue;
            }

            GameObject gameObject = GetOptionalMember(networkObject, "gameObject") as GameObject;
            entries.Add(new SpawnedNetworkObjectEntryData
            {
                networkObjectId = ReadOptionalUInt64(networkObject, "NetworkObjectId"),
                ownerClientId = ReadOptionalUInt64(networkObject, "OwnerClientId"),
                isPlayerObject = ReadOptionalBool(networkObject, "IsPlayerObject"),
                gameObjectName = gameObject != null ? gameObject.name : string.Empty,
                scenePath = gameObject != null ? BuildGameObjectPath(gameObject) : string.Empty,
                prefabHash = Convert.ToString(GetOptionalMember(networkObject, "PrefabIdHash")) ?? string.Empty
            });
        }

        NetSpawnedObjectsData data = new NetSpawnedObjectsData
        {
            totalCount = totalCount,
            returnedCount = entries.Count,
            truncated = totalCount > entries.Count,
            entries = entries.ToArray()
        };
        return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(data));
    }

    private static SimpleUnityMcpResponse HandleNetMetricsSnapshot(SimpleUnityMcpRequest request)
    {
        object networkManager = GetOptionalNetworkManager();
        ulong[] clientIds = ReadConnectedClientIds(networkManager);
        List<PerClientRttData> perClient = new List<PerClientRttData>(clientIds.Length);
        long rttToServerMs = -1;
        if (networkManager != null && ReadOptionalBool(networkManager, "IsListening"))
        {
            if (!ReadOptionalBool(networkManager, "IsServer") && TryReadNetworkRtt(networkManager, 0, true, out int serverRtt))
            {
                rttToServerMs = serverRtt;
            }

            for (int i = 0; i < clientIds.Length; i++)
            {
                if (TryReadNetworkRtt(networkManager, clientIds[i], false, out int rtt))
                {
                    perClient.Add(new PerClientRttData { clientId = clientIds[i], rttMs = rtt });
                }
            }
        }

        NetMetricsSnapshotData data = new NetMetricsSnapshotData
        {
            utc = DateTime.UtcNow.ToString("o"),
            isPlaying = EditorApplication.isPlaying,
            isListening = ReadOptionalBool(networkManager, "IsListening"),
            isServer = ReadOptionalBool(networkManager, "IsServer"),
            isClient = ReadOptionalBool(networkManager, "IsClient"),
            isHost = ReadOptionalBool(networkManager, "IsHost"),
            rttToServerMs = rttToServerMs,
            connectedClients = clientIds.Length,
            perClientRtt = perClient.ToArray()
        };
        return SimpleUnityMcpResponse.CreateSuccess(request.requestId, JsonUtility.ToJson(data));
    }

    private static bool TryReadNetworkRtt(object networkManager, ulong clientId, bool serverRtt, out int rttMs)
    {
        rttMs = -1;
        Type utilityType = ResolveOptionalType("NetcodeRttUtility");
        if (utilityType != null)
        {
            string methodName = serverRtt ? "TryGetServerRttMs" : "TryGetRttMs";
            object[] args = serverRtt
                ? new object[] { networkManager, 0 }
                : new object[] { networkManager, clientId, 0 };
            MethodInfo method = utilityType.GetMethod(methodName, OptionalStaticFlags);
            if (method != null)
            {
                try
                {
                    if (Convert.ToBoolean(method.Invoke(null, args)))
                    {
                        rttMs = Convert.ToInt32(args[args.Length - 1]);
                        return true;
                    }
                }
                catch
                {
                    // Fall through to the generic transport API.
                }
            }
        }

        object networkConfig = GetOptionalMember(networkManager, "NetworkConfig");
        object transport = GetOptionalMember(networkConfig, "NetworkTransport");
        if (transport == null || !TryInvokeOptionalMethod(transport, "GetCurrentRtt", new object[] { clientId }, out object result, out Exception error) || error != null || result == null)
        {
            return false;
        }

        ulong raw = Convert.ToUInt64(result);
        rttMs = raw > int.MaxValue ? int.MaxValue : (int)raw;
        return true;
    }

    private static NetActionData BuildNetActionData(string action, bool requested, string note)
    {
        object networkManager = GetOptionalNetworkManager();
        return new NetActionData
        {
            action = action,
            requested = requested,
            isPlaying = EditorApplication.isPlaying,
            hasNetworkManager = networkManager != null,
            hasGameManager = GetOptionalSessionManager() != null,
            isListening = ReadOptionalBool(networkManager, "IsListening"),
            isServer = ReadOptionalBool(networkManager, "IsServer"),
            isClient = ReadOptionalBool(networkManager, "IsClient"),
            isHost = ReadOptionalBool(networkManager, "IsHost"),
            note = note ?? string.Empty
        };
    }

    private static NetStatusData BuildNetStatusData()
    {
        object networkManager = GetOptionalNetworkManager();
        object sessionManager = GetOptionalSessionManager();
        ulong[] clientIds = ReadConnectedClientIds(networkManager);
        object networkConfig = GetOptionalMember(networkManager, "NetworkConfig");
        object transport = GetOptionalMember(networkConfig, "NetworkTransport");
        return new NetStatusData
        {
            isPlaying = EditorApplication.isPlaying,
            hasNetworkManager = networkManager != null,
            hasGameManager = sessionManager != null,
            isListening = ReadOptionalBool(networkManager, "IsListening"),
            isServer = ReadOptionalBool(networkManager, "IsServer"),
            isClient = ReadOptionalBool(networkManager, "IsClient"),
            isHost = ReadOptionalBool(networkManager, "IsHost"),
            localClientId = ReadOptionalUInt64(networkManager, "LocalClientId"),
            connectedClients = clientIds.Length,
            connectedClientIds = clientIds,
            transportType = transport != null ? transport.GetType().Name : string.Empty,
            transportKind = Convert.ToString(GetOptionalMember(sessionManager, "CurrentTransportKind")) ?? string.Empty,
            sessionCode = Convert.ToString(GetOptionalMember(sessionManager, "CurrentSessionCode")) ?? string.Empty
        };
    }

    private static object GetOptionalNetworkManager()
    {
        Type type = ResolveOptionalType(NetworkManagerTypeName, "Unity.Netcode.NetworkManager, Unity.Netcode.Runtime");
        return GetOptionalStaticMember(type, "Singleton");
    }

    private static object GetOptionalSessionManager()
    {
        Type type = ResolveOptionalType("GameManager");
        return GetOptionalStaticMember(type, "Instance");
    }

    private static ulong[] ReadConnectedClientIds(object networkManager)
    {
        IEnumerable values = GetOptionalMember(networkManager, "ConnectedClientsIds") as IEnumerable;
        if (values == null)
        {
            return Array.Empty<ulong>();
        }

        List<ulong> result = new List<ulong>();
        foreach (object value in values)
        {
            result.Add(Convert.ToUInt64(value));
        }

        return result.ToArray();
    }
}
