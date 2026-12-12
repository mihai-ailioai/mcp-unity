using NUnit.Framework;
using McpUnity.Resources;
using McpUnity.Tools;
using McpUnity.Utils;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace McpUnity.Tests
{
    /// <summary>
    /// Regression tests for GameObject serialization safety.
    /// </summary>
    public class GetGameObjectResourceTests
    {
        private GameObject _testObject;

        [SetUp]
        public void SetUp()
        {
            _testObject = new GameObject("GetGameObjectResourceTests_Object");
        }

        [TearDown]
        public void TearDown()
        {
            if (_testObject != null)
            {
                Object.DestroyImmediate(_testObject);
                _testObject = null;
            }
        }

        [Test]
        public void ObjectId_GameObjectAndComponent_AreStableDistinctAndRoundTrip()
        {
            int objectId = UnityObjectId.GetObjectId(_testObject);
            int componentId = UnityObjectId.GetObjectId(_testObject.transform);

            Assert.AreNotEqual(0, objectId);
            Assert.AreNotEqual(0, componentId);
            Assert.AreNotEqual(objectId, componentId);
            Assert.AreEqual(objectId, UnityObjectId.GetObjectId(_testObject));
            Assert.AreEqual(componentId, UnityObjectId.GetObjectId(_testObject.transform));
            Assert.AreSame(_testObject, UnityObjectId.ObjectFromId(objectId));
            Assert.AreSame(_testObject.transform, UnityObjectId.ObjectFromId(componentId));
        }

        [Test]
        public void ObjectId_NullAndZero_DoNotResolve()
        {
            Assert.AreEqual(0, UnityObjectId.GetObjectId(null));
            Assert.IsNull(UnityObjectId.ObjectFromId(0));
        }

#if UNITY_6000_3_OR_NEWER
        [Test]
        public void ObjectId_SyntheticHandle_ReservesNextIdAcrossDomainReloads()
        {
            int objectId = UnityObjectId.GetObjectId(_testObject);
            int nextId = UnityEditor.SessionState.GetInt("McpUnity.UnityObjectId.NextSyntheticId", 0);

            Assert.Greater(objectId, 0);
            Assert.Greater(nextId, objectId,
                "The next allocation must survive a domain reload to avoid reusing stale handles.");
            Assert.IsNull(UnityObjectId.ObjectFromId(nextId),
                "An unallocated handle must not fall through to Unity's object ID lookup.");
            Assert.IsNull(UnityObjectId.ObjectFromId(-1));
        }
#endif

        [Test]
        public void ObjectId_DestroyedObject_DoesNotResolveOrAliasReplacement()
        {
            int oldId = UnityObjectId.GetObjectId(_testObject);
            Object.DestroyImmediate(_testObject);

            Assert.AreEqual(0, UnityObjectId.GetObjectId(_testObject));
            Assert.IsTrue(UnityObjectId.ObjectFromId(oldId) == null);

            _testObject = new GameObject("GetGameObjectResourceTests_Replacement");
            Assert.AreNotEqual(oldId, UnityObjectId.GetObjectId(_testObject));
            Assert.IsTrue(UnityObjectId.ObjectFromId(oldId) == null);
        }

        [TestCase("detailed")]
        [TestCase("listing")]
        [TestCase("summary")]
        public void SerializedObjectId_IsNumericAndAcceptedByToolAndSharedLookup(string mode)
        {
            JObject serialized = mode == "detailed"
                ? GetGameObjectResource.GameObjectToJObject(_testObject, false)
                : mode == "listing"
                    ? GetGameObjectResource.GameObjectToListingJObject(_testObject)
                    : GetGameObjectResource.GameObjectToSummaryJObject(_testObject);

            Assert.AreEqual(JTokenType.Integer, serialized["instanceId"].Type);
            int objectId = serialized["instanceId"].ToObject<int>();
            Assert.AreEqual(UnityObjectId.GetObjectId(_testObject), objectId);

            JObject error = GameObjectToolUtils.FindGameObject(objectId, null, out GameObject found, out _);
            Assert.IsNull(error);
            Assert.AreSame(_testObject, found);

            JObject response = new GetGameObjectTool().Execute(new JObject
            {
                ["idOrName"] = objectId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["summary"] = true
            });
            Assert.AreEqual(true, response["success"]?.ToObject<bool>());
            Assert.AreEqual(objectId, response["instanceId"]?.ToObject<int>());
            Assert.AreEqual(objectId, response["gameObject"]?["instanceId"]?.ToObject<int>());
        }

        [Test]
        public void SceneReference_ComponentHandle_ResolvesComponentAndOwner()
        {
            JObject reference = new JObject
            {
                ["$ref"] = "scene",
                ["instanceId"] = UnityObjectId.GetObjectId(_testObject.transform),
                ["componentType"] = nameof(Transform)
            };

            Assert.AreSame(_testObject.transform,
                SerializedFieldUtils.ResolveObjectReference(reference, typeof(Transform)));
            Assert.AreSame(_testObject,
                SerializedFieldUtils.ResolveObjectReference(reference, typeof(GameObject)));
        }

        [Test]
        public void GameObjectToJObject_WithCollider_SkipsDetailedPropertiesForSafety()
        {
            // Arrange
            _testObject.AddComponent<BoxCollider>();

            // Act
            JObject result = GetGameObjectResource.GameObjectToJObject(_testObject, true);

            // Assert
            Assert.IsNotNull(result);

            JArray components = (JArray)result["components"];
            Assert.IsNotNull(components);

            JObject colliderJson = null;
            foreach (JToken component in components)
            {
                if (component?["type"]?.ToString() == nameof(BoxCollider))
                {
                    colliderJson = (JObject)component;
                    break;
                }
            }

            Assert.IsNotNull(colliderJson, "Expected serialized component list to include BoxCollider.");
            Assert.AreEqual(true, colliderJson["enabled"]?.ToObject<bool>());
            Assert.AreEqual(
                "Detailed property serialization skipped for safety",
                colliderJson["properties"]?["_skipped"]?.ToString());
        }
    }
}
