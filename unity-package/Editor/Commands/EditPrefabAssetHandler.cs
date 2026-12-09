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
                                    fieldInfo = SerializedPropertyWriter.FindFieldInHierarchy(
                                        comp.GetType(),
                                        fieldName
                                    );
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
                                    SerializedPropertyWriter.SetValue(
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
                    currentType = SerializedPropertyWriter.GetElementType(currentType);
                    if (currentType == null)
                        break;
                    i++;
                    continue;
                }

                FieldInfo field = SerializedPropertyWriter.FindFieldInHierarchy(
                    currentType,
                    segment
                );
                if (field == null)
                {
                    currentType = null;
                    break;
                }
                currentType = field.FieldType;
            }

            if (currentType != null)
                return currentType;

            return SerializedPropertyWriter.ResolvePPtrType(sp) ?? typeof(UnityEngine.Object);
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
                    EnumValueValidator.EnsureDefined(
                        targetType,
                        enumVal,
                        "Field",
                        fieldName,
                        strVal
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
    }
}
