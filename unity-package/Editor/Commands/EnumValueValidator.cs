using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEditor;

namespace Patina.Editor.Commands
{
    internal static class EnumValueValidator
    {
        internal static ulong EnumBits(object enumValue)
        {
            return Enum.GetUnderlyingType(enumValue.GetType()) == typeof(ulong)
                ? Convert.ToUInt64(enumValue)
                : unchecked((ulong)Convert.ToInt64(enumValue));
        }

        internal static bool IsDefinedEnumValue(Type enumType, object enumValue)
        {
            if (!enumType.IsDefined(typeof(FlagsAttribute), false))
                return Enum.IsDefined(enumType, enumValue);

            ulong mask = 0;
            foreach (object member in Enum.GetValues(enumType))
                mask |= EnumBits(member);
            return (EnumBits(enumValue) & ~mask) == 0;
        }

        internal static string DescribeEnumMembers(Type enumType)
        {
            var parts = new List<string>();
            foreach (string memberName in Enum.GetNames(enumType))
                parts.Add(
                    $"{memberName}={Enum.Format(enumType, Enum.Parse(enumType, memberName), "D")}"
                );
            return string.Join(", ", parts);
        }

        internal static ArgumentException Undefined(
            string label,
            string name,
            string value,
            Type enumType
        )
        {
            return new ArgumentException(
                $"{label} '{name}': {value} is not a defined value of enum '{enumType.Name}'. Valid members: {DescribeEnumMembers(enumType)}"
            );
        }

        internal static void EnsureDefined(
            Type enumType,
            object parsed,
            string label,
            string name,
            string rawValue
        )
        {
            if (!IsDefinedEnumValue(enumType, parsed))
                throw Undefined(label, name, rawValue, enumType);
        }

        internal static void ValidateInteger(Type enumType, int value, string label, string name)
        {
            object boxed = Enum.ToObject(enumType, value);
            if (
                EnumBits(boxed) != unchecked((ulong)(long)value)
                || !IsDefinedEnumValue(enumType, boxed)
            )
                throw Undefined(label, name, value.ToString(), enumType);
        }

        internal static void ValidateNativeInteger(SerializedProperty sp, int value, string name)
        {
            string[] names = sp.enumNames;
            if (names.Length == 0)
                throw new ArgumentException(
                    $"Field '{name}': {value} cannot be validated, no enum members could be read from the property"
                );

            int original = sp.intValue;
            var memberValues = new int[names.Length];
            try
            {
                for (int i = 0; i < names.Length; i++)
                {
                    sp.enumValueIndex = i;
                    memberValues[i] = sp.intValue;
                }
            }
            finally
            {
                sp.intValue = original;
            }

            Type managed = FindManagedEnum(sp, memberValues);
            if (managed != null)
            {
                ValidateInteger(managed, value, "Field", name);
                return;
            }

            if (Array.IndexOf(memberValues, value) >= 0)
                return;

            var parts = new List<string>();
            for (int i = 0; i < names.Length; i++)
                parts.Add($"{names[i]}={memberValues[i]}");
            throw new ArgumentException(
                $"Field '{name}': {value} is not a defined enum value. Valid members: {string.Join(", ", parts)}. Combinations are not supported for this field"
            );
        }

        private static Type FindManagedEnum(SerializedProperty sp, int[] memberValues)
        {
            UnityEngine.Object target = sp.serializedObject.targetObject;
            string path = sp.propertyPath;
            if (target == null || path.IndexOf('.') >= 0)
                return null;

            string last = path;
            if (last.StartsWith("m_"))
                last = last.Substring(2);

            var candidates = new List<string> { last };
            if (last.EndsWith("Flags") && last.Length > 5)
                candidates.Add(last.Substring(0, last.Length - 5));
            else if (last.EndsWith("Flag") && last.Length > 4)
                candidates.Add(last.Substring(0, last.Length - 4));

            const BindingFlags MemberFlags = BindingFlags.Public | BindingFlags.Instance;
            Type targetType = target.GetType();
            var expected = new HashSet<long>();
            foreach (int memberValue in memberValues)
                expected.Add(memberValue);

            foreach (string candidate in candidates)
            {
                foreach (PropertyInfo property in targetType.GetProperties(MemberFlags))
                    if (
                        string.Equals(property.Name, candidate, StringComparison.OrdinalIgnoreCase)
                        && MatchesMembers(property.PropertyType, expected)
                    )
                        return Nullable.GetUnderlyingType(property.PropertyType)
                            ?? property.PropertyType;

                foreach (FieldInfo field in targetType.GetFields(MemberFlags))
                    if (
                        string.Equals(field.Name, candidate, StringComparison.OrdinalIgnoreCase)
                        && MatchesMembers(field.FieldType, expected)
                    )
                        return Nullable.GetUnderlyingType(field.FieldType) ?? field.FieldType;
            }
            return null;
        }

        private static bool MatchesMembers(Type type, HashSet<long> expected)
        {
            Type enumType = Nullable.GetUnderlyingType(type) ?? type;
            if (!enumType.IsEnum)
                return false;

            var actual = new HashSet<long>();
            foreach (object member in Enum.GetValues(enumType))
                actual.Add(unchecked((long)EnumBits(member)));
            return actual.SetEquals(expected);
        }
    }
}
