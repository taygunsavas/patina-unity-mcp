using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace Patina.Editor.Commands
{
    public sealed class EditPrefabAssetHandler : ICommandHandler
    {
        public async Task<object> HandleAsync(JObject parameters)
        {
            string assetPath = parameters?["asset_path"]?.Value<string>();
            JArray actions = parameters?["actions"] as JArray;

            if (string.IsNullOrEmpty(assetPath))
                throw new ArgumentException("asset_path is required");
            if (actions == null || actions.Count == 0)
                throw new ArgumentException("actions array is required and cannot be empty");

            string capturedPath = assetPath;
            JArray capturedActions = actions;

            return await MainThreadQueue.EnqueueAsync(() =>
            {
                GameObject root = PrefabUtility.LoadPrefabContents(capturedPath);
                if (root == null)
                    throw new InvalidOperationException(
                        $"Failed to load prefab contents at: {capturedPath}"
                    );

                var onValidateRunner = new PrefabOnValidateRunner(root.name);

                try
                {
                    foreach (JToken actToken in capturedActions)
                    {
                        JObject action = actToken as JObject;
                        if (action == null)
                            continue;

                        string actionType = action["action_type"]?.Value<string>();
                        string transformPath = action["transform_path"]?.Value<string>();

                        GameObject targetGo = ObjectReferenceResolver.FindByPath(
                            root,
                            transformPath
                        );
                        if (targetGo == null)
                            throw new InvalidOperationException(
                                $"GameObject not found at path '{transformPath}' inside prefab"
                            );

                        switch (actionType)
                        {
                            case "add_component":
                            {
                                string compType = action["component_type"]?.Value<string>();
                                if (string.IsNullOrEmpty(compType))
                                    throw new ArgumentException(
                                        "component_type is required for add_component"
                                    );
                                Type type = FindType(compType);
                                if (type == null)
                                    throw new InvalidOperationException(
                                        $"Component type '{compType}' not found"
                                    );
                                if (targetGo.AddComponent(type) == null)
                                    throw new InvalidOperationException(
                                        $"Unity rejected adding component '{compType}' at {DescribePath(transformPath)}. Check the Unity console, for example for a conflicting component"
                                    );
                                onValidateRunner.Track(transformPath, type);
                                break;
                            }
                            case "remove_component":
                            {
                                string compType = action["component_type"]?.Value<string>();
                                if (string.IsNullOrEmpty(compType))
                                    throw new ArgumentException(
                                        "component_type is required for remove_component"
                                    );
                                Component comp = GetComponentByName(targetGo, compType);
                                if (comp == null)
                                    throw new InvalidOperationException(
                                        $"Component '{compType}' not found at {DescribePath(transformPath)}"
                                    );
                                if (comp is Transform)
                                    throw new InvalidOperationException(
                                        $"The Transform at {DescribePath(transformPath)} cannot be removed; use remove_child to remove the GameObject"
                                    );
                                Type removedType = comp.GetType();
                                UnityEngine.Object.DestroyImmediate(comp, true);
                                if (comp != null)
                                    throw new InvalidOperationException(
                                        $"Component '{compType}' at {DescribePath(transformPath)} could not be removed, another component may require it"
                                    );
                                onValidateRunner.Untrack(transformPath, removedType);
                                break;
                            }
                            case "add_child":
                            {
                                string childName = action["child_name"]?.Value<string>();
                                if (string.IsNullOrEmpty(childName))
                                    throw new ArgumentException(
                                        "child_name is required for add_child"
                                    );
                                GameObject child = new GameObject(childName);
                                child.transform.SetParent(targetGo.transform, false);
                                GameObjectPropertyApplier.ApplyOptional(child, action);
                                break;
                            }
                            case "remove_child":
                            {
                                if (
                                    targetGo == root
                                    && (
                                        string.IsNullOrEmpty(transformPath)
                                        || transformPath == "/"
                                        || transformPath == "."
                                    )
                                )
                                    throw new InvalidOperationException(
                                        "Cannot remove the root GameObject of a prefab"
                                    );
                                UnityEngine.Object.DestroyImmediate(targetGo, true);
                                onValidateRunner.RemoveSubtree(transformPath);
                                break;
                            }
                            case "set_field":
                            {
                                string compType = action["component_type"]?.Value<string>();
                                string fieldName = action["field_name"]?.Value<string>();
                                JToken value = action["value"];

                                if (GameObjectPropertyApplier.IsGameObjectTarget(compType))
                                {
                                    if (string.IsNullOrEmpty(fieldName))
                                        throw new ArgumentException(
                                            "field_name is required for set_field"
                                        );
                                    if (value == null)
                                        throw new ArgumentException(
                                            "value is required for set_field"
                                        );
                                    GameObjectPropertyApplier.ApplyField(
                                        targetGo,
                                        fieldName,
                                        value,
                                        targetGo == root,
                                        string.IsNullOrEmpty(compType)
                                    );
                                    if (
                                        string.Equals(
                                            fieldName,
                                            "name",
                                            StringComparison.OrdinalIgnoreCase
                                        )
                                    )
                                        onValidateRunner.Rename(transformPath, targetGo.name);
                                    break;
                                }

                                if (string.IsNullOrEmpty(fieldName))
                                    throw new ArgumentException(
                                        "field_name is required for set_field"
                                    );
                                if (value == null)
                                    throw new ArgumentException("value is required for set_field");

                                Component comp = GetComponentByName(targetGo, compType);
                                if (comp == null)
                                    throw new InvalidOperationException(
                                        $"Component '{compType}' not found on path '{transformPath}'"
                                    );

                                onValidateRunner.Track(transformPath, comp.GetType());
                                var so = new SerializedObject(comp);
                                var sp = so.FindProperty(fieldName);
                                FieldInfo fieldInfo = null;
                                if (sp == null)
                                {
                                    fieldInfo = FindFieldInHierarchy(comp.GetType(), fieldName);
                                    if (fieldInfo == null)
                                        sp = FindUnityNamedProperty(so, fieldName);
                                }
                                if (sp == null)
                                {
                                    if (fieldInfo != null)
                                    {
                                        if (
                                            typeof(UnityEngine.Object).IsAssignableFrom(
                                                fieldInfo.FieldType
                                            )
                                        )
                                        {
                                            var refContext = new ObjectReferenceContext
                                            {
                                                SearchRoot = root,
                                                SelfAssetPath = capturedPath,
                                                AllowSceneObjects = false,
                                            };
                                            if (
                                                !ObjectReferenceResolver.TryResolve(
                                                    value,
                                                    fieldInfo.FieldType,
                                                    refContext,
                                                    out UnityEngine.Object resolvedRef,
                                                    out string refError
                                                )
                                            )
                                                throw new ArgumentException(
                                                    $"Field '{fieldName}': {refError}"
                                                );
                                            fieldInfo.SetValue(comp, resolvedRef);
                                        }
                                        else
                                        {
                                            object converted = ConvertValue(
                                                value,
                                                fieldInfo.FieldType,
                                                fieldName
                                            );
                                            fieldInfo.SetValue(comp, converted);
                                        }
                                        EditorUtility.SetDirty(comp);
                                    }
                                    else
                                    {
                                        throw new InvalidOperationException(
                                            $"SerializedProperty or Field '{fieldName}' not found on '{comp.GetType().Name}'. Available serialized properties: {ListSerializedProperties(so)}"
                                        );
                                    }
                                }
                                else
                                {
                                    Type expectedType = ResolveFieldType(
                                        comp.GetType(),
                                        sp.propertyPath,
                                        sp
                                    );
                                    var refContext = new ObjectReferenceContext
                                    {
                                        SearchRoot = root,
                                        SelfAssetPath = capturedPath,
                                        AllowSceneObjects = false,
                                    };
                                    SetSerializedPropertyValue(
                                        sp,
                                        value,
                                        expectedType,
                                        refContext,
                                        fieldName
                                    );
                                    so.ApplyModifiedProperties();
                                }
                                break;
                            }
                            default:
                                throw new ArgumentException($"Unknown action_type: {actionType}");
                        }
                    }

                    PrefabUtility.SaveAsPrefabAsset(root, capturedPath);
                }
                finally
                {
                    PrefabUtility.UnloadPrefabContents(root);
                }

                AssetDatabase.ImportAsset(capturedPath, ImportAssetOptions.ForceUpdate);

                JArray warnings = onValidateRunner.Run(capturedPath);

                var result = new JObject
                {
                    ["success"] = true,
                    ["changedAssets"] = new JArray(capturedPath),
                };
                if (warnings.Count > 0)
                    result["warnings"] = warnings;
                return result;
            });
        }

        private static Type FindType(string typeName)
        {
            return AddComponentHandler.FindType(typeName);
        }

        private static Component GetComponentByName(GameObject go, string typeName)
        {
            return AddComponentHandler.GetComponentByName(go, typeName);
        }

        private static string DescribePath(string transformPath)
        {
            return string.IsNullOrEmpty(transformPath) ? "root" : $"'{transformPath}'";
        }

        private static SerializedProperty FindUnityNamedProperty(
            SerializedObject so,
            string fieldName
        )
        {
            if (fieldName.Contains('.'))
                return null;
            string unityName = "m_" + char.ToUpperInvariant(fieldName[0]) + fieldName.Substring(1);
            return so.FindProperty(unityName);
        }

        private static string ListSerializedProperties(SerializedObject so)
        {
            var names = new List<string>();
            SerializedProperty it = so.GetIterator();
            bool enterChildren = true;
            while (it.NextVisible(enterChildren))
            {
                enterChildren = false;
                if (it.propertyPath != "m_Script")
                    names.Add(it.propertyPath);
            }
            return string.Join(", ", names);
        }

        private static FieldInfo FindFieldInHierarchy(Type type, string fieldName)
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

        private static Type ResolveFieldType(
            Type componentType,
            string propertyPath,
            SerializedProperty sp
        )
        {
            string[] segments = propertyPath.Split('.');
            Type currentType = componentType;

            for (int i = 0; i < segments.Length; i++)
            {
                string segment = segments[i];

                if (
                    segment == "Array"
                    && i + 1 < segments.Length
                    && segments[i + 1].StartsWith("data[")
                )
                {
                    currentType = GetElementType(currentType);
                    if (currentType == null)
                        break;
                    i++;
                    continue;
                }

                FieldInfo field = FindFieldInHierarchy(currentType, segment);
                if (field == null)
                {
                    currentType = null;
                    break;
                }
                currentType = field.FieldType;
            }

            if (currentType != null)
                return currentType;

            return ResolvePPtrType(sp) ?? typeof(UnityEngine.Object);
        }

        private static Type ResolvePPtrType(SerializedProperty sp)
        {
            string spType = sp.type;
            if (spType != null && spType.StartsWith("PPtr<$") && spType.EndsWith(">"))
                return AddComponentHandler.FindType(spType.Substring(6, spType.Length - 7));
            return null;
        }

        private static Type GetElementType(Type collectionType)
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

        private static object ConvertValue(JToken token, Type targetType, string fieldName)
        {
            if (token is JValue jv && jv.Type == JTokenType.String)
            {
                string s = jv.Value<string>();
                if (s != null && s.TrimStart().StartsWith("["))
                {
                    try
                    {
                        token = JArray.Parse(s);
                    }
                    catch { }
                }
            }

            if (targetType == typeof(int) || targetType == typeof(long))
            {
                ObjectReferenceResolver.EnsureScalar(token, $"field '{fieldName}'");
                return token.Value<int>();
            }
            if (targetType == typeof(float))
            {
                ObjectReferenceResolver.EnsureScalar(token, $"field '{fieldName}'");
                return token.Value<float>();
            }
            if (targetType == typeof(double))
            {
                ObjectReferenceResolver.EnsureScalar(token, $"field '{fieldName}'");
                return token.Value<double>();
            }
            if (targetType == typeof(bool))
            {
                ObjectReferenceResolver.EnsureScalar(token, $"field '{fieldName}'");
                return token.Value<bool>();
            }
            if (targetType == typeof(string))
            {
                ObjectReferenceResolver.EnsureScalar(token, $"field '{fieldName}'");
                return token.Value<string>();
            }

            if (targetType == typeof(Vector2) && token is JArray a2 && a2.Count >= 2)
                return new Vector2(a2[0].Value<float>(), a2[1].Value<float>());

            if (targetType == typeof(Vector3) && token is JArray a3 && a3.Count >= 3)
                return new Vector3(
                    a3[0].Value<float>(),
                    a3[1].Value<float>(),
                    a3[2].Value<float>()
                );

            if (targetType == typeof(Vector4) && token is JArray a4 && a4.Count >= 4)
                return new Vector4(
                    a4[0].Value<float>(),
                    a4[1].Value<float>(),
                    a4[2].Value<float>(),
                    a4[3].Value<float>()
                );

            if (targetType == typeof(Color) && token is JArray ac)
            {
                float r = ac.Count > 0 ? ac[0].Value<float>() : 0f;
                float g = ac.Count > 1 ? ac[1].Value<float>() : 0f;
                float b = ac.Count > 2 ? ac[2].Value<float>() : 0f;
                float a = ac.Count > 3 ? ac[3].Value<float>() : 1f;
                return new Color(r, g, b, a);
            }

            if (targetType.IsEnum)
            {
                ObjectReferenceResolver.EnsureScalar(token, $"field '{fieldName}'");
                string strVal = token.Value<string>();
                if (Enum.TryParse(targetType, strVal, ignoreCase: true, out var enumVal))
                {
                    if (!IsDefinedEnumValue(targetType, enumVal))
                        throw new ArgumentException(
                            $"Field '{fieldName}': '{strVal}' is not a defined value of enum '{targetType.Name}'. Valid members: {DescribeEnumMembers(targetType)}"
                        );
                    return enumVal;
                }
                throw new ArgumentException(
                    $"'{strVal}' is not a valid value for enum type '{targetType.Name}'"
                );
            }

            throw new ArgumentException(
                $"Field '{fieldName}' has unsupported type '{targetType.Name}'"
            );
        }

        private static ulong EnumBits(object enumValue)
        {
            return Enum.GetUnderlyingType(enumValue.GetType()) == typeof(ulong)
                ? Convert.ToUInt64(enumValue)
                : unchecked((ulong)Convert.ToInt64(enumValue));
        }

        private static bool IsDefinedEnumValue(Type enumType, object enumValue)
        {
            if (!enumType.IsDefined(typeof(FlagsAttribute), false))
                return Enum.IsDefined(enumType, enumValue);

            ulong mask = 0;
            foreach (object member in Enum.GetValues(enumType))
                mask |= EnumBits(member);
            return (EnumBits(enumValue) & ~mask) == 0;
        }

        private static string DescribeEnumMembers(Type enumType)
        {
            var parts = new List<string>();
            foreach (object member in Enum.GetValues(enumType))
                parts.Add($"{member}={Enum.Format(enumType, member, "D")}");
            return string.Join(", ", parts);
        }

        private static void ValidateNativeEnumValue(
            SerializedProperty sp,
            int value,
            string fieldName
        )
        {
            string[] names = sp.enumNames;
            int original = sp.intValue;
            var memberValues = new int[names.Length];
            for (int i = 0; i < names.Length; i++)
            {
                sp.enumValueIndex = i;
                memberValues[i] = sp.intValue;
            }
            sp.intValue = original;

            if (Array.IndexOf(memberValues, value) >= 0)
                return;

            bool flagsShaped = true;
            int mask = 0;
            foreach (int member in memberValues)
            {
                if (member == 0)
                    continue;
                if (member < 0 || (member & (member - 1)) != 0 || (mask & member) != 0)
                {
                    flagsShaped = false;
                    break;
                }
                mask |= member;
            }
            if (flagsShaped && (value & ~mask) == 0 && value >= 0)
                return;

            var parts = new List<string>();
            for (int i = 0; i < names.Length; i++)
                parts.Add($"{names[i]}={memberValues[i]}");
            throw new ArgumentException(
                $"Field '{fieldName}': {value} is not a defined enum value. Valid members: {string.Join(", ", parts)}"
            );
        }

        private static void SetSerializedPropertyValue(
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
                        {
                            object boxed = Enum.ToObject(enumType, enumInt);
                            if (
                                EnumBits(boxed) != unchecked((ulong)(long)enumInt)
                                || !IsDefinedEnumValue(enumType, boxed)
                            )
                                throw new ArgumentException(
                                    $"Field '{fieldName}': {enumInt} is not a defined value of enum '{enumType.Name}'. Valid members: {DescribeEnumMembers(enumType)}"
                                );
                            sp.intValue = enumInt;
                        }
                        else
                        {
                            ValidateNativeEnumValue(sp, enumInt, fieldName);
                            sp.intValue = enumInt;
                        }
                    }
                    else
                    {
                        string enumStr = token.Value<string>();
                        string[] names = sp.enumNames;
                        int index = Array.IndexOf(names, enumStr);
                        if (index >= 0)
                            sp.enumValueIndex = index;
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
                case SerializedPropertyType.Generic when sp.isArray:
                    SetSerializedArray(sp, token, expectedType, context, fieldName);
                    break;
                default:
                    throw new NotSupportedException(
                        $"SerializedPropertyType {sp.propertyType} is not supported"
                    );
            }
        }

        private static void SetSerializedArray(
            SerializedProperty sp,
            JToken token,
            Type expectedType,
            ObjectReferenceContext context,
            string fieldName
        )
        {
            if (token is JValue jv && jv.Type == JTokenType.String)
            {
                string s = jv.Value<string>();
                if (s != null && s.TrimStart().StartsWith("["))
                {
                    try
                    {
                        token = JArray.Parse(s);
                    }
                    catch { }
                }
            }
            if (!(token is JArray items))
                throw new ArgumentException($"Field '{fieldName}' requires a JSON array value");

            Type declaredElementType = GetElementType(expectedType);
            bool deriveElementType =
                declaredElementType == null || declaredElementType == typeof(UnityEngine.Object);
            sp.arraySize = items.Count;
            if (items.Count > 0)
            {
                SerializedProperty first = sp.GetArrayElementAtIndex(0);
                if (first.propertyType == SerializedPropertyType.Generic && !first.isArray)
                    throw new NotSupportedException(
                        $"Field '{fieldName}' holds structs or classes; set their members with paths like '{fieldName}.Array.data[0].member'"
                    );
            }
            for (int i = 0; i < items.Count; i++)
            {
                SerializedProperty element = sp.GetArrayElementAtIndex(i);
                Type elementType = deriveElementType
                    ? ResolvePPtrType(element) ?? typeof(UnityEngine.Object)
                    : declaredElementType;
                SetSerializedPropertyValue(
                    element,
                    items[i],
                    elementType,
                    context,
                    $"{fieldName}[{i}]"
                );
            }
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
    }
}
