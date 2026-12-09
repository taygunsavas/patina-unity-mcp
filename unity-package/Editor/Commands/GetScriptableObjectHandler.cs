using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace Patina.Editor.Commands
{
    public sealed class GetScriptableObjectHandler : ICommandHandler
    {
        public async Task<object> HandleAsync(JObject parameters)
        {
            string assetPath = parameters?["asset_path"]?.Value<string>();
            if (string.IsNullOrEmpty(assetPath))
                throw new ArgumentException("asset_path is required");

            string capturedPath = assetPath;

            return await MainThreadQueue.EnqueueAsync(() =>
            {
                var so = AssetDatabase.LoadAssetAtPath<ScriptableObject>(capturedPath);
                if (so == null)
                    throw new InvalidOperationException(
                        $"ScriptableObject not found at: {capturedPath}"
                    );

                var type = so.GetType();
                var fields = new JObject();

                foreach (FieldInfo field in GetSerializedFields(type))
                {
                    if (field.GetCustomAttribute<HideInInspector>() != null)
                        continue;

                    try
                    {
                        var value = field.GetValue(so);
                        fields[field.Name] = SerializeFieldValue(value);
                    }
                    catch
                    {
                        fields[field.Name] = "<error>";
                    }
                }

                return new JObject
                {
                    ["assetPath"] = capturedPath,
                    ["typeName"] = type.FullName,
                    ["fields"] = fields,
                };
            });
        }

        private const int MaxDepth = 10;

        private static JToken SerializeFieldValue(object value)
        {
            return SerializeValue(value, 0);
        }

        private static JToken SerializeValue(object value, int depth)
        {
            if (value == null)
                return JValue.CreateNull();
            switch (value)
            {
                case int i:
                    return i;
                case float f:
                    return f;
                case double d:
                    return d;
                case bool b:
                    return b;
                case string s:
                    return s;
                case long l:
                    return l;
                case Enum e:
                    return Enum.IsDefined(e.GetType(), e) ? e.ToString() : Convert.ToInt64(e);
                case Vector2 v2:
                    return new JArray(v2.x, v2.y);
                case Vector3 v3:
                    return new JArray(v3.x, v3.y, v3.z);
                case Vector2Int v2i:
                    return new JArray(v2i.x, v2i.y);
                case Vector3Int v3i:
                    return new JArray(v3i.x, v3i.y, v3i.z);
                case Vector4 v4:
                    return new JArray(v4.x, v4.y, v4.z, v4.w);
                case Quaternion q:
                    return new JArray(q.x, q.y, q.z, q.w);
                case Color c:
                    return new JArray(c.r, c.g, c.b, c.a);
                case LayerMask mask:
                    return mask.value;
                case Color32 c32:
                    return new JArray(c32.r / 255f, c32.g / 255f, c32.b / 255f, c32.a / 255f);
                case UnityEngine.Object obj:
                    return obj != null ? $"@{obj.GetType().Name}:{obj.name}" : null;
                case char ch:
                    return ch.ToString();
            }

            Type type = value.GetType();
            if (type.IsPrimitive || value is decimal)
            {
                try
                {
                    return JToken.FromObject(value);
                }
                catch
                {
                    return value.ToString();
                }
            }

            if (depth >= MaxDepth)
                return value.ToString();

            if (value is System.Collections.IDictionary)
                return value.ToString();

            if (value is System.Collections.IList list)
            {
                var array = new JArray();
                foreach (object element in list)
                    array.Add(SerializeValue(element, depth + 1));
                return array;
            }

            if (IsUnityEngineValueType(type) && !type.IsSerializable)
            {
                try
                {
                    return JToken.FromObject(value);
                }
                catch
                {
                    return value.ToString();
                }
            }

            if (!type.IsSerializable)
                return value.ToString();

            var members = new JObject();
            foreach (FieldInfo field in GetSerializedFields(type))
                members[field.Name] = SerializeValue(field.GetValue(value), depth + 1);
            return members;
        }

        private static bool IsUnitySerializableType(Type type)
        {
            if (type.IsEnum || type == typeof(string))
                return true;
            if (type.IsPrimitive)
                return true;
            if (
                type == typeof(Vector2)
                || type == typeof(Vector3)
                || type == typeof(Vector4)
                || type == typeof(Vector2Int)
                || type == typeof(Vector3Int)
                || type == typeof(Quaternion)
                || type == typeof(Color)
                || type == typeof(Color32)
            )
                return true;
            if (typeof(UnityEngine.Object).IsAssignableFrom(type))
                return true;
            if (type.IsArray)
                return type.GetArrayRank() == 1
                    && IsUnitySerializableElement(type.GetElementType());
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>))
                return IsUnitySerializableElement(type.GetGenericArguments()[0]);
            return IsUnityEngineValueType(type) || IsSerializableClassOrStruct(type);
        }

        private static bool IsUnityEngineValueType(Type type)
        {
            string ns = type.Namespace;
            return (ns == "UnityEngine" || (ns != null && ns.StartsWith("UnityEngine.")))
                && !type.IsAbstract
                && !type.IsInterface
                && !type.ContainsGenericParameters
                && !typeof(Delegate).IsAssignableFrom(type);
        }

        private static bool IsUnitySerializableElement(Type element)
        {
            if (element.IsArray)
                return false;
            if (element.IsGenericType && element.GetGenericTypeDefinition() == typeof(List<>))
                return false;
            return IsUnitySerializableType(element);
        }

        private static bool IsSerializableClassOrStruct(Type type)
        {
            if (
                type == typeof(object)
                || type.IsAbstract
                || type.IsInterface
                || type.IsGenericTypeDefinition
                || type.ContainsGenericParameters
                || !type.IsSerializable
            )
                return false;
            if (typeof(Delegate).IsAssignableFrom(type))
                return false;
            if (typeof(System.Collections.IDictionary).IsAssignableFrom(type))
                return false;
            return true;
        }

        private static List<FieldInfo> GetSerializedFields(Type type)
        {
            var chain = new List<Type>();
            for (
                Type current = type;
                current != null && current != typeof(object);
                current = current.BaseType
            )
                chain.Insert(0, current);

            var fields = new List<FieldInfo>();
            foreach (Type level in chain)
            {
                foreach (
                    FieldInfo field in level.GetFields(
                        BindingFlags.Public
                            | BindingFlags.NonPublic
                            | BindingFlags.Instance
                            | BindingFlags.DeclaredOnly
                    )
                )
                {
                    if (
                        field.IsStatic
                        || field.IsLiteral
                        || field.IsInitOnly
                        || field.IsNotSerialized
                    )
                        continue;
                    if (!field.IsPublic && field.GetCustomAttribute<SerializeField>() == null)
                        continue;
                    if (field.GetCustomAttribute<SerializeReference>() != null)
                        continue;
                    if (!IsUnitySerializableType(field.FieldType))
                        continue;
                    fields.Add(field);
                }
            }
            return fields;
        }
    }
}
