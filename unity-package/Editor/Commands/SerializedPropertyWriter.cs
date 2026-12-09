using System;
using System.Collections.Generic;
using System.Reflection;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace Patina.Editor.Commands
{
    internal static class SerializedPropertyWriter
    {
        internal static void SetValue(
            SerializedProperty sp,
            JToken token,
            Type expectedType,
            ObjectReferenceContext context,
            string fieldName
        )
        {
            switch (sp.propertyType)
            {
                case SerializedPropertyType.Integer:
                    ObjectReferenceResolver.EnsureScalar(token, $"field '{fieldName}'");
                    sp.intValue = token.Value<int>();
                    break;
                case SerializedPropertyType.Boolean:
                    ObjectReferenceResolver.EnsureScalar(token, $"field '{fieldName}'");
                    sp.boolValue = token.Value<bool>();
                    break;
                case SerializedPropertyType.Float:
                    ObjectReferenceResolver.EnsureScalar(token, $"field '{fieldName}'");
                    sp.floatValue = token.Value<float>();
                    break;
                case SerializedPropertyType.String:
                    ObjectReferenceResolver.EnsureScalar(token, $"field '{fieldName}'");
                    sp.stringValue = token.Value<string>();
                    break;
                case SerializedPropertyType.Color:
                    sp.colorValue = ParseColor(token);
                    break;
                case SerializedPropertyType.Vector2:
                    sp.vector2Value = ParseVector2(token);
                    break;
                case SerializedPropertyType.Vector3:
                    sp.vector3Value = ParseVector3(token);
                    break;
                case SerializedPropertyType.Vector4:
                    sp.vector4Value = ParseVector4(token);
                    break;
                case SerializedPropertyType.Vector2Int:
                    sp.vector2IntValue = ParseVector2Int(token, fieldName);
                    break;
                case SerializedPropertyType.Vector3Int:
                    sp.vector3IntValue = ParseVector3Int(token, fieldName);
                    break;
                case SerializedPropertyType.Quaternion:
                    sp.quaternionValue = ParseQuaternion(token);
                    break;
                case SerializedPropertyType.Enum:
                    ObjectReferenceResolver.EnsureScalar(token, $"field '{fieldName}'");
                    if (token.Type == JTokenType.Integer)
                    {
                        int enumInt = token.Value<int>();
                        Type enumType =
                            expectedType == null
                                ? null
                                : Nullable.GetUnderlyingType(expectedType) ?? expectedType;
                        if (enumType != null && enumType.IsEnum)
                            EnumValueValidator.ValidateInteger(
                                enumType,
                                enumInt,
                                "Field",
                                fieldName
                            );
                        else
                            EnumValueValidator.ValidateNativeInteger(sp, enumInt, fieldName);
                        sp.intValue = enumInt;
                    }
                    else
                    {
                        string enumStr = token.Value<string>();
                        string[] names = sp.enumNames;
                        int index = Array.IndexOf(names, enumStr);
                        if (index >= 0)
                            sp.enumValueIndex = index;
                        else if (long.TryParse(enumStr, out _))
                            throw new ArgumentException(
                                $"Field '{fieldName}': '{enumStr}' is a string, pass the underlying value as a JSON number"
                            );
                        else
                            throw new ArgumentException(
                                $"Enum value '{enumStr}' not found in property enum names"
                            );
                    }
                    break;
                case SerializedPropertyType.ObjectReference:
                    if (
                        !ObjectReferenceResolver.TryResolve(
                            token,
                            expectedType,
                            context,
                            out UnityEngine.Object resolvedValue,
                            out string resolveError
                        )
                    )
                        throw new ArgumentException($"Field '{fieldName}': {resolveError}");

                    sp.objectReferenceValue = resolvedValue;

                    if (resolvedValue != null && sp.objectReferenceValue == null)
                        throw new ArgumentException(
                            $"Unity rejected the assignment of {resolvedValue.GetType().FullName} to field '{fieldName}', type mismatch"
                        );
                    break;
                case SerializedPropertyType.ArraySize:
                    ObjectReferenceResolver.EnsureScalar(token, $"field '{fieldName}'");
                    if (token.Type != JTokenType.Integer || token.Value<int>() < 0)
                        throw new ArgumentException(
                            $"Field '{fieldName}' must be a non-negative integer"
                        );
                    sp.intValue = token.Value<int>();
                    break;
                case SerializedPropertyType.ManagedReference:
                    throw new NotSupportedException(
                        $"Field '{fieldName}' is a [SerializeReference] field, which is not supported"
                    );
                case SerializedPropertyType.Generic when sp.isArray:
                    SetArray(sp, token, expectedType, context, fieldName);
                    break;
                case SerializedPropertyType.Generic:
                    SetObject(sp, token, expectedType, context, fieldName);
                    break;
                default:
                    throw new NotSupportedException(
                        $"SerializedPropertyType {sp.propertyType} is not supported"
                    );
            }
        }

        internal static FieldInfo FindFieldInHierarchy(Type type, string fieldName)
        {
            for (Type current = type; current != null; current = current.BaseType)
            {
                FieldInfo field = current.GetField(
                    fieldName,
                    BindingFlags.Public
                        | BindingFlags.NonPublic
                        | BindingFlags.Instance
                        | BindingFlags.DeclaredOnly
                );
                if (field != null)
                    return field;
            }
            return null;
        }

        internal static Type ResolvePPtrType(SerializedProperty sp)
        {
            string spType = sp.type;
            if (spType != null && spType.StartsWith("PPtr<$") && spType.EndsWith(">"))
                return AddComponentHandler.FindType(spType.Substring(6, spType.Length - 7));
            return null;
        }

        internal static Type GetElementType(Type collectionType)
        {
            if (collectionType == null)
                return null;
            if (collectionType.IsArray)
                return collectionType.GetElementType();
            if (collectionType.IsGenericType)
            {
                Type[] args = collectionType.GetGenericArguments();
                if (args.Length == 1)
                    return args[0];
            }
            return null;
        }

        private static JToken ParseEmbedded(JToken token, char opener)
        {
            if (token is JValue jv && jv.Type == JTokenType.String)
            {
                string s = jv.Value<string>();
                if (s != null && s.TrimStart().StartsWith(opener.ToString()))
                {
                    try
                    {
                        return JToken.Parse(s);
                    }
                    catch { }
                }
            }
            return token;
        }

        private static void SetObject(
            SerializedProperty sp,
            JToken token,
            Type expectedType,
            ObjectReferenceContext context,
            string fieldName
        )
        {
            if (!(ParseEmbedded(token, '{') is JObject members))
                throw new ArgumentException(
                    $"Field '{fieldName}' holds a nested class or struct and requires a JSON object value"
                );

            var resolved = new List<(SerializedProperty child, JToken value, string key)>();
            foreach (JProperty member in members.Properties())
            {
                SerializedProperty child = sp.FindPropertyRelative(member.Name);
                if (child == null)
                    throw new ArgumentException(
                        $"Field '{fieldName}' has no member '{member.Name}'. Available members: {ListMembers(sp)}"
                    );
                resolved.Add((child, member.Value, member.Name));
            }

            foreach ((SerializedProperty child, JToken value, string key) in resolved)
            {
                FieldInfo memberField =
                    expectedType == null ? null : FindFieldInHierarchy(expectedType, key);
                Type memberType =
                    memberField?.FieldType ?? ResolvePPtrType(child) ?? typeof(UnityEngine.Object);
                SetValue(child, value, memberType, context, $"{fieldName}.{key}");
            }
        }

        private static string ListMembers(SerializedProperty sp)
        {
            var names = new List<string>();
            SerializedProperty end = sp.GetEndProperty();
            SerializedProperty it = sp.Copy();
            bool enterChildren = true;
            while (it.Next(enterChildren) && !SerializedProperty.EqualContents(it, end))
            {
                enterChildren = false;
                names.Add(it.name);
            }
            return string.Join(", ", names);
        }

        private static void SetArray(
            SerializedProperty sp,
            JToken token,
            Type expectedType,
            ObjectReferenceContext context,
            string fieldName
        )
        {
            token = ParseEmbedded(token, '[');
            if (!(token is JArray items))
                throw new ArgumentException($"Field '{fieldName}' requires a JSON array value");

            Type declaredElementType = GetElementType(expectedType);
            bool deriveElementType =
                declaredElementType == null || declaredElementType == typeof(UnityEngine.Object);
            int oldSize = sp.arraySize;
            sp.arraySize = items.Count;
            for (int i = 0; i < items.Count; i++)
            {
                SerializedProperty element = sp.GetArrayElementAtIndex(i);
                Type elementType = deriveElementType
                    ? ResolvePPtrType(element) ?? typeof(UnityEngine.Object)
                    : declaredElementType;
                if (
                    i >= oldSize
                    && element.propertyType == SerializedPropertyType.Generic
                    && !element.isArray
                    && !deriveElementType
                    && CanReset(elementType)
                )
                    element.boxedValue = CreateDefault(elementType);
                SetValue(element, items[i], elementType, context, $"{fieldName}[{i}]");
            }
        }

        private static bool CanReset(Type type)
        {
            if (
                type == null
                || type.IsAbstract
                || type.IsInterface
                || type.ContainsGenericParameters
            )
                return false;
            return !typeof(UnityEngine.Object).IsAssignableFrom(type);
        }

        private static object CreateDefault(Type type)
        {
            if (type.IsValueType)
                return Activator.CreateInstance(type);
            bool hasConstructor =
                type.GetConstructor(
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                    null,
                    Type.EmptyTypes,
                    null
                ) != null;
            return hasConstructor
                ? Activator.CreateInstance(type, true)
                : System.Runtime.Serialization.FormatterServices.GetUninitializedObject(type);
        }

        private static Color ParseColor(JToken token)
        {
            if (token is JArray arr)
            {
                float r = arr.Count > 0 ? arr[0].Value<float>() : 0f;
                float g = arr.Count > 1 ? arr[1].Value<float>() : 0f;
                float b = arr.Count > 2 ? arr[2].Value<float>() : 0f;
                float a = arr.Count > 3 ? arr[3].Value<float>() : 1f;
                return new Color(r, g, b, a);
            }
            throw new ArgumentException("Color must be a JSON array [r, g, b, a]");
        }

        private static Vector2 ParseVector2(JToken token)
        {
            if (token is JArray arr && arr.Count >= 2)
            {
                return new Vector2(arr[0].Value<float>(), arr[1].Value<float>());
            }
            throw new ArgumentException("Vector2 must be a JSON array [x, y]");
        }

        private static Vector3 ParseVector3(JToken token)
        {
            if (token is JArray arr && arr.Count >= 3)
            {
                return new Vector3(
                    arr[0].Value<float>(),
                    arr[1].Value<float>(),
                    arr[2].Value<float>()
                );
            }
            throw new ArgumentException("Vector3 must be a JSON array [x, y, z]");
        }

        private static Vector4 ParseVector4(JToken token)
        {
            if (token is JArray arr && arr.Count >= 4)
            {
                return new Vector4(
                    arr[0].Value<float>(),
                    arr[1].Value<float>(),
                    arr[2].Value<float>(),
                    arr[3].Value<float>()
                );
            }
            throw new ArgumentException("Vector4 must be a JSON array [x, y, z, w]");
        }

        private static Quaternion ParseQuaternion(JToken token)
        {
            if (token is JArray arr && arr.Count >= 4)
            {
                return new Quaternion(
                    arr[0].Value<float>(),
                    arr[1].Value<float>(),
                    arr[2].Value<float>(),
                    arr[3].Value<float>()
                );
            }
            throw new ArgumentException("Quaternion must be a JSON array [x, y, z, w]");
        }

        private static int[] ParseIntComponents(
            JToken token,
            string[] names,
            string typeName,
            string fieldName
        )
        {
            string shape =
                $"{typeName} must be an integer array [{string.Join(", ", names)}] or an object {{{string.Join(", ", names)}}}";
            var values = new int[names.Length];
            if (token is JArray arr)
            {
                if (arr.Count != names.Length)
                    throw new ArgumentException($"Field '{fieldName}': {shape}");
                for (int i = 0; i < names.Length; i++)
                    values[i] = ReadInt(arr[i], names[i], shape, fieldName);
                return values;
            }
            if (token is JObject obj)
            {
                foreach (JProperty property in obj.Properties())
                    if (Array.IndexOf(names, property.Name) < 0)
                        throw new ArgumentException(
                            $"Field '{fieldName}': unknown key '{property.Name}'. {shape}"
                        );
                for (int i = 0; i < names.Length; i++)
                {
                    if (!obj.TryGetValue(names[i], out JToken component))
                        throw new ArgumentException(
                            $"Field '{fieldName}': missing '{names[i]}'. {shape}"
                        );
                    values[i] = ReadInt(component, names[i], shape, fieldName);
                }
                return values;
            }
            throw new ArgumentException($"Field '{fieldName}': {shape}");
        }

        private static int ReadInt(JToken token, string name, string shape, string fieldName)
        {
            if (token.Type != JTokenType.Integer)
                throw new ArgumentException(
                    $"Field '{fieldName}': component '{name}' must be an integer. {shape}"
                );
            try
            {
                return token.Value<int>();
            }
            catch (OverflowException)
            {
                throw new ArgumentException(
                    $"Field '{fieldName}': component '{name}' is out of range for an integer. {shape}"
                );
            }
        }

        private static Vector2Int ParseVector2Int(JToken token, string fieldName)
        {
            int[] v = ParseIntComponents(token, new[] { "x", "y" }, "Vector2Int", fieldName);
            return new Vector2Int(v[0], v[1]);
        }

        private static Vector3Int ParseVector3Int(JToken token, string fieldName)
        {
            int[] v = ParseIntComponents(token, new[] { "x", "y", "z" }, "Vector3Int", fieldName);
            return new Vector3Int(v[0], v[1], v[2]);
        }
    }
}
