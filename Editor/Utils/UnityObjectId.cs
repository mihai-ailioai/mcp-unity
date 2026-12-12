using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace McpUnity.Utils
{
    /// <summary>
    /// Keeps the numeric MCP object ID contract across Unity object identity APIs.
    /// IDs are editor-session handles, not persistent asset or scene identifiers.
    /// </summary>
    public static class UnityObjectId
    {
#if MCP_UNITY_ENTITY_ID_API
        private const string NextIdSessionKey = "McpUnity.UnityObjectId.NextSyntheticId";
        private static int _nextSyntheticId = SessionState.GetInt(NextIdSessionKey, 1);
        private static readonly Dictionary<EntityId, int> PublicIdsByEntityId = new Dictionary<EntityId, int>();
        private static readonly Dictionary<int, EntityId> EntityIdsByPublicId = new Dictionary<int, EntityId>();
#endif

        public static int GetObjectId(Object unityObject)
        {
            if (unityObject == null)
            {
                return 0;
            }

#if MCP_UNITY_ENTITY_ID_API
            EntityId entityId = unityObject.GetEntityId();
            if (!PublicIdsByEntityId.TryGetValue(entityId, out int publicId))
            {
                // Keep the counter across domain reloads, but not the mappings. Old
                // handles then fail closed instead of pointing at unrelated objects.
                if (_nextSyntheticId <= 0 || _nextSyntheticId == int.MaxValue)
                {
                    throw new System.InvalidOperationException("MCP object ID handles exhausted for this editor session.");
                }

                publicId = _nextSyntheticId++;
                SessionState.SetInt(NextIdSessionKey, _nextSyntheticId);
                PublicIdsByEntityId[entityId] = publicId;
                EntityIdsByPublicId[publicId] = entityId;
            }

            return publicId;
#else
            return unityObject.GetInstanceID();
#endif
        }

        public static Object ObjectFromId(int objectId)
        {
            if (objectId == 0)
            {
                return null;
            }

#if MCP_UNITY_ENTITY_ID_API
            return EntityIdsByPublicId.TryGetValue(objectId, out EntityId entityId)
                ? EditorUtility.EntityIdToObject(entityId)
                : null;
#else
            return EditorUtility.InstanceIDToObject(objectId);
#endif
        }
    }
}
