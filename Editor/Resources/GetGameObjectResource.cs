using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using UnityEditor;
using McpUnity.Utils;
using Newtonsoft.Json.Linq;

namespace McpUnity.Resources
{
    /// <summary>
    /// Resource for retrieving detailed information about a specific GameObject
    /// </summary>
    public class GetGameObjectResource : McpResourceBase
    {
        public GetGameObjectResource()
        {
            Name = "get_gameobject";
            Description = "Retrieves detailed information about a specific GameObject by instance ID or object name or path";
            Uri = "unity://gameobject/{idOrName}";
        }
        
        /// <summary>
        /// Fetch information about a specific GameObject
        /// </summary>
        /// <param name="parameters">Resource parameters as a JObject. Should include 'objectPathId' which can be either an instance ID or a path</param>
        /// <returns>A JObject containing the GameObject data</returns>
        public override JObject Fetch(JObject parameters)
        {
            // Validate parameters
            if (parameters == null || !parameters.ContainsKey("idOrName"))
            {
                return new JObject
                {
                    ["success"] = false,
                    ["message"] = "Missing required parameter: idOrName"
                };
            }

            string idOrName = parameters["idOrName"]?.ToObject<string>();
            bool summary = parameters["summary"]?.ToObject<bool>() ?? false;
            
            if (string.IsNullOrEmpty(idOrName))
            {
                return new JObject
                {
                    ["success"] = false,
                    ["message"] = "Parameter 'objectPathId' cannot be null or empty"
                };
            }

            GameObject gameObject = null;
            
            // Try to parse as an instance ID first
            if (int.TryParse(idOrName, out int instanceId))
            {
                // Numeric MCP handles are resolved through the version-compatible ID map.
                UnityEngine.Object unityObject = UnityObjectId.ObjectFromId(instanceId);
                gameObject = unityObject as GameObject;
            }
            else
            {
                // Otherwise, treat it as a name or hierarchical path
                gameObject = PrefabStageUtils.FindGameObject(idOrName);
            }
            
            // Check if the GameObject was found
            if (gameObject == null)
            {
                return new JObject
                {
                    ["success"] = false,
                    ["message"] = $"GameObject with '{idOrName}' reference not found. Make sure the GameObject exists and is loaded in the current scene(s)."
                };
            }

            // Convert the GameObject to a JObject
            JObject gameObjectData = summary 
                ? GameObjectToListingJObject(gameObject) 
                : GameObjectToJObject(gameObject, true);
                
            // Create the response
            return new JObject
            {
                ["success"] = true,
                ["message"] = summary
                    ? $"Retrieved summary for GameObject '{gameObject.name}'"
                    : $"Retrieved GameObject data for '{gameObject.name}'",
                ["gameObject"] = gameObjectData,
                ["instanceId"] = UnityObjectId.GetObjectId(gameObject)
            };
        }

        /// <summary>
        /// Convert a GameObject to a summary JObject containing only name,
        /// component type names, and children. Useful for quickly scanning large hierarchies
        /// without the overhead of full component property serialization.
        /// 
        /// Two compression strategies keep large prefabs under the 1 MB indexing limit:
        /// 1. Depth limiting: children beyond <paramref name="maxDepth"/> levels are
        ///    flattened into compact single-line strings in a "deepChildren" array.
        /// 2. Sibling deduplication: siblings with identical component sets and identical
        ///    subtree shapes are collapsed into a single representative with a "count" field
        ///    (e.g., 60 identical Stone objects become one entry with count=60).
        /// </summary>
        /// <param name="gameObject">The GameObject to convert</param>
        /// <param name="maxDepth">Maximum nesting depth for full JSON objects (default 3).
        /// Children beyond this depth are flattened into compact strings.</param>
        /// <returns>A lightweight JObject representing the GameObject</returns>
        public static JObject GameObjectToSummaryJObject(GameObject gameObject, int maxDepth = 3)
        {
            return GameObjectToSummaryJObjectInternal(gameObject, 0, maxDepth);
        }

        private static JObject GameObjectToSummaryJObjectInternal(GameObject gameObject, int currentDepth, int maxDepth)
        {
            if (gameObject == null) return null;
            
            // Collect component type names (excluding Transform which every GO has)
            var componentTypes = GetComponentTypeNames(gameObject);
            
            JObject result = new JObject
            {
                ["name"] = gameObject.name,
                ["components"] = new JArray(componentTypes.ToArray()),
            };

            if (gameObject.transform.childCount == 0)
            {
                return result;
            }

            if (currentDepth < maxDepth)
            {
                // Within depth limit: recurse normally, then deduplicate siblings
                var childObjects = new List<JObject>();
                foreach (Transform child in gameObject.transform)
                {
                    JObject childObj = GameObjectToSummaryJObjectInternal(child.gameObject, currentDepth + 1, maxDepth);
                    if (childObj != null)
                    {
                        childObjects.Add(childObj);
                    }
                }
                result["children"] = DeduplicateSiblings(childObjects);
            }
            else
            {
                // Beyond depth limit: flatten all descendants into compact strings
                var deepEntries = new List<string>();
                CollectDeepChildrenFlat(gameObject.transform, deepEntries);
                // Deduplicate flat entries too
                result["deepChildren"] = DeduplicateFlatEntries(deepEntries);
            }
            
            return result;
        }

        /// <summary>
        /// Returns component type names for a GameObject, excluding plain Transform
        /// (which every GameObject has implicitly). RectTransform is kept because it
        /// signals UI context and distinguishes UI elements from regular GameObjects.
        /// </summary>
        private static List<string> GetComponentTypeNames(GameObject gameObject)
        {
            var typeNames = new List<string>();
            Component[] components = gameObject.GetComponents<Component>();
            foreach (Component component in components)
            {
                if (component == null) continue;
                string typeName = component.GetType().Name;
                if (typeName != "Transform")
                {
                    typeNames.Add(typeName);
                }
            }
            return typeNames;
        }

        /// <summary>
        /// Computes a structural fingerprint of a summary JObject for deduplication.
        /// Two siblings are "identical" if they have the same component set and
        /// the same recursive subtree shape (ignoring names and counts).
        /// </summary>
        private static string ComputeStructureFingerprint(JObject obj)
        {
            var sb = new System.Text.StringBuilder();
            ComputeFingerprintRecursive(obj, sb);
            return sb.ToString();
        }

        private static void ComputeFingerprintRecursive(JObject obj, System.Text.StringBuilder sb)
        {
            // Components signature
            JArray comps = obj["components"] as JArray;
            if (comps != null)
            {
                sb.Append("C:");
                foreach (var c in comps) sb.Append(c.ToString()).Append(',');
            }
            sb.Append('|');

            // Recurse into children
            JArray children = obj["children"] as JArray;
            if (children != null)
            {
                sb.Append("CH:");
                foreach (JObject child in children)
                {
                    sb.Append('{');
                    ComputeFingerprintRecursive(child, sb);
                    sb.Append('}');
                }
            }

            // Deep children signature
            JArray deep = obj["deepChildren"] as JArray;
            if (deep != null)
            {
                sb.Append("DC:");
                foreach (var d in deep) sb.Append(d.ToString()).Append(',');
            }
        }

        /// <summary>
        /// Collapses siblings with identical structure into a single representative
        /// with a "count" field. Preserves ordering by using first occurrence.
        /// </summary>
        private static JArray DeduplicateSiblings(List<JObject> siblings)
        {
            if (siblings.Count <= 1)
            {
                return new JArray(siblings.ToArray());
            }

            // Group by structural fingerprint, preserving insertion order
            var groups = new List<KeyValuePair<string, List<JObject>>>();
            var fingerToIndex = new Dictionary<string, int>();

            foreach (JObject sibling in siblings)
            {
                string fp = ComputeStructureFingerprint(sibling);
                if (fingerToIndex.TryGetValue(fp, out int idx))
                {
                    groups[idx].Value.Add(sibling);
                }
                else
                {
                    fingerToIndex[fp] = groups.Count;
                    groups.Add(new KeyValuePair<string, List<JObject>>(fp, new List<JObject> { sibling }));
                }
            }

            JArray result = new JArray();
            foreach (var group in groups)
            {
                JObject representative = group.Value[0];
                if (group.Value.Count > 1)
                {
                    // Collect unique base names (strip trailing " (N)" numbering)
                    var baseNames = new HashSet<string>();
                    foreach (JObject obj in group.Value)
                    {
                        string name = obj["name"]?.ToString() ?? "";
                        baseNames.Add(StripInstanceNumber(name));
                    }
                    
                    representative = (JObject)representative.DeepClone();
                    representative["name"] = string.Join("/", baseNames);
                    representative["count"] = group.Value.Count;
                }
                result.Add(representative);
            }

            return result;
        }

        /// <summary>
        /// Strips trailing " (N)" instance numbering from a GameObject name.
        /// "Stone01 (14)" -> "Stone01", "Car01" -> "Car01"
        /// </summary>
        private static string StripInstanceNumber(string name)
        {
            if (string.IsNullOrEmpty(name)) return name;
            
            // Find " (N)" pattern anywhere in the string, not just at the end.
            // This handles both "Stone01 (14)" and "tree_Elm_low (62) (MeshFilter, MeshRenderer)"
            int searchStart = 0;
            while (true)
            {
                int parenStart = name.IndexOf(" (", searchStart, StringComparison.Ordinal);
                if (parenStart < 0) return name;
                
                int closeIdx = name.IndexOf(')', parenStart + 2);
                if (closeIdx < 0) return name;
                
                string inside = name.Substring(parenStart + 2, closeIdx - parenStart - 2);
                bool allDigits = inside.Length > 0;
                foreach (char c in inside)
                {
                    if (!char.IsDigit(c)) { allDigits = false; break; }
                }
                
                if (allDigits)
                {
                    // Remove the " (N)" portion and return
                    return name.Substring(0, parenStart) + name.Substring(closeIdx + 1);
                }
                
                // Not digits — skip past this "(" and keep searching
                searchStart = closeIdx + 1;
            }
        }

        /// <summary>
        /// Recursively collects all descendants as compact single-line strings:
        /// "Name (Component1, Component2)" or just "Name" if only Transform.
        /// </summary>
        private static void CollectDeepChildrenFlat(Transform parent, List<string> output)
        {
            foreach (Transform child in parent)
            {
                if (child == null) continue;
                
                GameObject go = child.gameObject;
                var typeNames = GetComponentTypeNames(go);
                
                string entry = typeNames.Count > 0
                    ? $"{go.name} ({string.Join(", ", typeNames)})"
                    : go.name;
                output.Add(entry);
                
                // Recurse into this child's descendants
                if (child.childCount > 0)
                {
                    CollectDeepChildrenFlat(child, output);
                }
            }
        }

        /// <summary>
        /// Deduplicates flat string entries, collapsing identical ones into
        /// "entry (xN)" format.
        /// </summary>
        private static JArray DeduplicateFlatEntries(List<string> entries)
        {
            if (entries.Count <= 1)
            {
                return new JArray(entries.ToArray());
            }

            // Group preserving order of first occurrence
            var groups = new List<KeyValuePair<string, int>>();
            var entryToIndex = new Dictionary<string, int>();

            foreach (string entry in entries)
            {
                // Normalize: strip instance numbers for grouping
                string normalized = StripInstanceNumber(entry);
                if (entryToIndex.TryGetValue(normalized, out int idx))
                {
                    groups[idx] = new KeyValuePair<string, int>(groups[idx].Key, groups[idx].Value + 1);
                }
                else
                {
                    entryToIndex[normalized] = groups.Count;
                    groups.Add(new KeyValuePair<string, int>(entry, 1));
                }
            }

            JArray result = new JArray();
            foreach (var group in groups)
            {
                if (group.Value > 1)
                {
                    result.Add($"{StripInstanceNumber(group.Key)} (x{group.Value})");
                }
                else
                {
                    result.Add(group.Key);
                }
            }

            return result;
        }

        /// <summary>
        /// Convert a GameObject to a listing JObject with name, instanceId, and component type
        /// names for every child — no deduplication, no depth limit, no property serialization.
        /// This is the default "summary" mode for interactive agent use, where individual identity
        /// matters (e.g. for reparenting or targeting specific objects).
        /// For Context Engine indexing, use <see cref="GameObjectToSummaryJObject"/> instead.
        /// </summary>
        /// <param name="gameObject">The GameObject to convert</param>
        /// <returns>A JObject with name, instanceId, components (type names), and children</returns>
        public static JObject GameObjectToListingJObject(GameObject gameObject)
        {
            if (gameObject == null) return null;
            
            var componentTypes = GetComponentTypeNames(gameObject);
            
            JObject result = new JObject
            {
                ["name"] = gameObject.name,
                ["instanceId"] = UnityObjectId.GetObjectId(gameObject),
                ["components"] = new JArray(componentTypes.ToArray()),
            };

            if (gameObject.transform.childCount > 0)
            {
                JArray childrenArray = new JArray();
                foreach (Transform child in gameObject.transform)
                {
                    JObject childObj = GameObjectToListingJObject(child.gameObject);
                    if (childObj != null)
                    {
                        childrenArray.Add(childObj);
                    }
                }
                result["children"] = childrenArray;
            }
            
            return result;
        }

        /// <summary>
        /// Convert a GameObject to a JObject with its hierarchy
        /// </summary>
        /// <param name="gameObject">The GameObject to convert</param>
        /// <param name="includeDetailedComponents">Whether to include detailed component information</param>
        /// <returns>A JObject representing the GameObject</returns>
        public static JObject GameObjectToJObject(GameObject gameObject, bool includeDetailedComponents)
        {
            if (gameObject == null) return null;
            
            // Add children
            JArray childrenArray = new JArray();
            foreach (Transform child in gameObject.transform)
            {
                childrenArray.Add(GameObjectToJObject(child.gameObject, includeDetailedComponents));
            }
            
            // Create a JObject for the game object
            JObject gameObjectJson = new JObject
            {
                ["name"] = gameObject.name,
                ["activeSelf"] = gameObject.activeSelf,
                ["activeInHierarchy"] = gameObject.activeInHierarchy,
                ["tag"] = gameObject.tag,
                ["layer"] = gameObject.layer,
                ["layerName"] = LayerMask.LayerToName(gameObject.layer),
                ["instanceId"] = UnityObjectId.GetObjectId(gameObject),
                ["components"] = GetComponentsInfo(gameObject, includeDetailedComponents),
                ["children"] = childrenArray
            };
            
            return gameObjectJson;
        }
        
        /// <summary>
        /// Namespace prefixes for components with native/C++ code that crash when accessed via reflection.
        /// These components will only have basic info (type, enabled) serialized, not detailed properties.
        /// </summary>
        private static readonly string[] UnsafeNamespacePrefixes = new string[]
        {
            "Pathfinding",  // A* Pathfinding Project
            "FMOD",         // FMOD audio
            "FMODUnity",    // FMOD Unity integration
        };

        /// <summary>
        /// Component base types that should never have public properties reflected because some native-backed getters
        /// can crash the Unity editor before a managed exception is thrown.
        /// </summary>
        private static readonly Type[] UnsafeDetailedInspectionBaseTypes = new Type[]
        {
            typeof(Collider)
        };

        /// <summary>
        /// Common expensive or unsafe properties that should be skipped for all component types.
        /// </summary>
        private static readonly HashSet<string> GloballySkippedPropertyNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "mesh",
            "sharedMesh",
            "material",
            "materials",
            "sharedMaterial",
            "sharedMaterials",
            "sprite",
            "mainTexture",
            "mainTextureOffset",
            "mainTextureScale"
        };

        /// <summary>
        /// Per-component property denylist for getters known to be unsafe via reflection.
        /// Keys are matched against the declaring component type and its base types.
        /// </summary>
        private static readonly Dictionary<Type, HashSet<string>> SkippedPropertiesByComponentType = new Dictionary<Type, HashSet<string>>
        {
            [typeof(Collider)] = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "GeometryHolder"
            }
        };
        
        /// <summary>
        /// Check if a component type is from a native plugin that may crash when accessed via reflection
        /// </summary>
        private static bool IsUnsafeNativeComponent(Type componentType)
        {
            if (componentType == null) return true;
            
            string fullName = componentType.FullName ?? "";
            string namespaceName = componentType.Namespace ?? "";
            
            foreach (string prefix in UnsafeNamespacePrefixes)
            {
                if (namespaceName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                    fullName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            
            return false;
        }

        /// <summary>
        /// Check if a component type is unsafe to inspect in detail.
        /// </summary>
        private static bool ShouldSkipDetailedInspection(Type componentType)
        {
            if (IsUnsafeNativeComponent(componentType))
            {
                return true;
            }

            foreach (Type unsafeBaseType in UnsafeDetailedInspectionBaseTypes)
            {
                if (unsafeBaseType.IsAssignableFrom(componentType))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Get information about the components attached to a GameObject
        /// </summary>
        /// <param name="gameObject">The GameObject to get components from</param>
        /// <param name="includeDetailedInfo">Whether to include detailed component information</param>
        /// <returns>A JArray containing component information</returns>
        private static JArray GetComponentsInfo(GameObject gameObject, bool includeDetailedInfo = false)
        {
            Component[] components = gameObject.GetComponents<Component>();
            JArray componentsArray = new JArray();
            
            foreach (Component component in components)
            {
                if (component == null) continue;
                
                Type componentType = component.GetType();
                bool skipDetailedInspection = ShouldSkipDetailedInspection(componentType);
                
                JObject componentJson = new JObject
                {
                    ["type"] = componentType.Name,
                    ["enabled"] = IsComponentEnabled(component)
                };

                // Add detailed information if requested and component is safe to inspect
                if (includeDetailedInfo)
                {
                    if (skipDetailedInspection)
                    {
                        componentJson["properties"] = new JObject
                        {
                            ["_skipped"] = "Detailed property serialization skipped for safety"
                        };
                    }
                    else
                    {
                        componentJson["properties"] = GetComponentProperties(component);
                    }
                }
                    
                componentsArray.Add(componentJson);
            }
            
            return componentsArray;
        }
        
        /// <summary>
        /// Check if a component is enabled (if it has an enabled property)
        /// </summary>
        /// <param name="component">The component to check</param>
        /// <returns>True if the component is enabled, false otherwise</returns>
        private static bool IsComponentEnabled(Component component)
        {
            // Check if the component is a Behaviour (has enabled property)
            if (component is Behaviour behaviour)
            {
                return behaviour.enabled;
            }
            
            // Check if the component is a Renderer
            if (component is Renderer renderer)
            {
                return renderer.enabled;
            }
            
            // Check if the component is a Collider
            if (component is Collider collider)
            {
                return collider.enabled;
            }
            
            // Default to true for components without an enabled property
            return true;
        }

        /// <summary>
        /// Maximum depth for serializing nested objects to prevent stack overflow from circular references
        /// </summary>
        private const int MaxSerializationDepth = 5;
        
        /// <summary>
        /// Maximum items to serialize in a collection to prevent excessive output
        /// </summary>
        private const int MaxCollectionItems = 50;

        /// <summary>
        /// Get all serialized fields, public fields and public properties of a component
        /// </summary>
        /// <param name="component">The component to get properties from</param>
        /// <returns>A JObject containing all the component properties</returns>
        private static JObject GetComponentProperties(Component component)
        {
            if (component == null) return null;

            JObject propertiesJson = new JObject();
            Type componentType = component.GetType();
            
            // Track visited objects to prevent circular reference loops
            HashSet<object> visited = new HashSet<object>(new ReferenceEqualityComparer());

            // Get serialized fields (both public and private with SerializeField attribute)
            FieldInfo[] fields = componentType.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            foreach (FieldInfo field in fields)
            {
                // Include public fields and serialized private fields
                bool isSerializedField = field.IsPublic || field.GetCustomAttributes(typeof(SerializeField), true).Length > 0;

                if (!isSerializedField) continue;
                try
                {
                    object value = field.GetValue(component);
                    propertiesJson[field.Name] = SerializeValue(value, 0, visited);
                }
                catch (Exception)
                {
                    // Skip fields that cannot be serialized
                    propertiesJson[field.Name] = "Unable to serialize";
                }
            }

            // Get public properties
            PropertyInfo[] properties = componentType.GetProperties(BindingFlags.Public | BindingFlags.Instance);
            foreach (PropertyInfo property in properties)
            {
                // Only include properties with a getter and skip properties that might cause issues or are not useful
                if (!property.CanRead || ShouldSkipProperty(componentType, property)) continue;
                
                try
                {
                    object value = property.GetValue(component);
                    propertiesJson[property.Name] = SerializeValue(value, 0, visited);
                }
                catch (Exception)
                {
                    // Skip properties that cannot be serialized
                    propertiesJson[property.Name] = "Unable to serialize";
                }
            }

            return propertiesJson;
        }
        
        /// <summary>
        /// Reference equality comparer for tracking visited objects (prevents circular reference infinite loops)
        /// </summary>
        private class ReferenceEqualityComparer : IEqualityComparer<object>
        {
            public new bool Equals(object x, object y) => ReferenceEquals(x, y);
            public int GetHashCode(object obj) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj);
        }

        /// <summary>
        /// Determine if a property should be skipped during serialization
        /// </summary>
        /// <param name="property">The property to check</param>
        /// <returns>True if the property should be skipped, false otherwise</returns>
        private static bool ShouldSkipProperty(Type componentType, PropertyInfo property)
        {
            if (property == null)
            {
                return true;
            }

            // Skip non-public getters and indexers exposed as properties.
            if (property.GetMethod == null || !property.GetMethod.IsPublic || property.GetIndexParameters().Length > 0)
            {
                return true;
            }

            if (GloballySkippedPropertyNames.Contains(property.Name))
            {
                return true;
            }

            foreach (KeyValuePair<Type, HashSet<string>> skippedEntry in SkippedPropertiesByComponentType)
            {
                if (skippedEntry.Key.IsAssignableFrom(componentType) &&
                    skippedEntry.Value.Contains(property.Name))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Serialize a value to a JToken with depth limiting and circular reference protection
        /// </summary>
        /// <param name="value">The value to serialize</param>
        /// <param name="depth">Current recursion depth</param>
        /// <param name="visited">Set of already visited reference objects to detect circular references</param>
        /// <returns>A JToken representing the value</returns>
        private static JToken SerializeValue(object value, int depth = 0, HashSet<object> visited = null)
        {
            if (value == null)
                return JValue.CreateNull();
            
            // Depth limit check to prevent stack overflow
            if (depth > MaxSerializationDepth)
                return "[max depth exceeded]";
            
            Type valueType = value.GetType();
            
            // For reference types (excluding strings), check for circular references
            if (!valueType.IsValueType && !(value is string))
            {
                if (visited == null)
                    visited = new HashSet<object>(new ReferenceEqualityComparer());
                    
                if (visited.Contains(value))
                    return "[circular reference]";
                    
                visited.Add(value);
            }

            // Handle common Unity types
            if (value is Vector2 vector2)
                return new JObject { ["x"] = vector2.x, ["y"] = vector2.y };

            if (value is Vector3 vector3)
                return new JObject { ["x"] = vector3.x, ["y"] = vector3.y, ["z"] = vector3.z };

            if (value is Vector4 vector4)
                return new JObject { ["x"] = vector4.x, ["y"] = vector4.y, ["z"] = vector4.z, ["w"] = vector4.w };

            if (value is Quaternion quaternion)
                return new JObject { ["x"] = quaternion.x, ["y"] = quaternion.y, ["z"] = quaternion.z, ["w"] = quaternion.w };

            if (value is Color color)
                return new JObject { ["r"] = color.r, ["g"] = color.g, ["b"] = color.b, ["a"] = color.a };

            if (value is Bounds bounds)
                return new JObject { 
                    ["center"] = SerializeValue(bounds.center, depth + 1, visited), 
                    ["size"] = SerializeValue(bounds.size, depth + 1, visited) 
                };

            if (value is Rect rect)
                return new JObject { ["x"] = rect.x, ["y"] = rect.y, ["width"] = rect.width, ["height"] = rect.height };

            if (value is UnityEngine.Object unityObject)
                return unityObject != null ? unityObject.name : null;

            // Handle arrays and lists with item limit
            if (value is System.Collections.IList list)
            {
                JArray array = new JArray();
                int count = 0;
                foreach (var item in list)
                {
                    if (count >= MaxCollectionItems)
                    {
                        array.Add($"[... and {list.Count - count} more items]");
                        break;
                    }
                    array.Add(SerializeValue(item, depth + 1, visited));
                    count++;
                }
                return array;
            }

            // Handle dictionaries with item limit
            if (value is System.Collections.IDictionary dict)
            {
                JObject obj = new JObject();
                int count = 0;
                foreach (System.Collections.DictionaryEntry entry in dict)
                {
                    if (count >= MaxCollectionItems)
                    {
                        obj["_truncated"] = $"{dict.Count - count} more entries";
                        break;
                    }
                    obj[entry.Key.ToString()] = SerializeValue(entry.Value, depth + 1, visited);
                    count++;
                }
                return obj;
            }

            // Handle enum by using the name
            if (value is Enum enumValue)
                return enumValue.ToString();

            // Handle primitive types directly
            if (valueType.IsPrimitive || value is string || value is decimal)
            {
                return JToken.FromObject(value);
            }

            // For complex types we don't recognize, return type name to avoid unsafe deep serialization
            return $"[{valueType.Name}]";
        }
    }
}
