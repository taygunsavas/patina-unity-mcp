using System;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace Patina.Editor.Commands
{
    public sealed class RemoveComponentHandler : ICommandHandler
    {
        public async Task<object> HandleAsync(JObject parameters)
        {
            string gameObjectName = parameters?["game_object_name"]?.Value<string>();
            string componentType = parameters?["component_type"]?.Value<string>();

            if (string.IsNullOrEmpty(gameObjectName))
                throw new ArgumentException("game_object_name is required");
            if (string.IsNullOrEmpty(componentType))
                throw new ArgumentException("component_type is required");

            string capturedName = gameObjectName;
            string capturedType = componentType;

            JObject result = await MainThreadQueue.EnqueueAsync(() =>
            {
                GameObject go = GameObjectFinder.Find(capturedName);
                if (go == null)
                    throw new InvalidOperationException($"GameObject '{capturedName}' not found");

                Component comp = AddComponentHandler.GetComponentByName(go, capturedType);
                if (comp == null)
                    throw new InvalidOperationException(
                        $"Component '{capturedType}' not found on '{capturedName}'"
                    );

                if (comp is Transform)
                    throw new InvalidOperationException(
                        $"The Transform on '{capturedName}' cannot be removed; delete the GameObject instead"
                    );

                string typeName = comp.GetType().Name;
                Undo.DestroyObjectImmediate(comp);
                if (comp != null)
                    throw new InvalidOperationException(
                        $"Component '{capturedType}' on '{capturedName}' could not be removed, another component may require it"
                    );
                EditorUtility.SetDirty(go);

                return new JObject
                {
                    ["gameObject"] = capturedName,
                    ["removedComponent"] = typeName,
                    ["success"] = true,
                };
            });

            return result;
        }
    }
}
