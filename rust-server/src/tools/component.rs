use schemars::JsonSchema;
use serde::{Deserialize, Serialize};

#[derive(Debug, Deserialize, Serialize, JsonSchema)]
pub struct AddComponentArgs {
    /// Name of the target GameObject.
    pub game_object_name: String,
    /// Component type name. Short name (e.g. "Rigidbody") or fully qualified (e.g. "UnityEngine.Rigidbody") both work.
    pub component_type: String,
}

#[derive(Debug, Deserialize, Serialize, JsonSchema)]
pub struct SetPropertyArgs {
    /// Name of the target GameObject.
    pub game_object_name: String,
    /// Component type name (e.g. "Transform", "Rigidbody").
    pub component_type: String,
    /// Member name to set (e.g. "mass", "useGravity", "position"). Matches public fields, public writable properties and [SerializeField] fields, including private ones declared on base classes.
    pub property_name: String,
    /// Value as JSON matching the property type: float → 1.5, bool → true, int → 42, string → "text",
    /// Vector2 → [0.0,0.0], Vector3 → [0.0,0.0,0.0], Color → [1.0,0.0,0.0,1.0], Quaternion → [0.0,0.0,0.0,1.0].
    /// Object reference fields accept null, an "Assets/..." path, a 32-char GUID, a transform path, or {"transform_path": "Child", "component_type": "Ns.Type"}. A transform path is resolved against the root of the target GameObject's own hierarchy.
    /// Enum fields take a member name such as "Center" or the member's underlying integer value, not its declaration index; a value that is not a defined member fails, and [Flags] enums accept combinations of defined bits.
    /// Serialized fields holding nested [Serializable] classes and structs take a JSON object: the given keys are written, the others keep their value, and an unknown key fails with the available member names.
    /// Lists and arrays take a JSON array and are resized to its length; new struct or class elements start from the type's C# default. Vector2Int and Vector3Int take integer arrays [x,y] / [x,y,z] or objects {"x":1,"y":2}.
    /// The shape of plain data matches get_scriptable_object output.
    pub value: serde_json::Value,
}

#[derive(Debug, Deserialize, Serialize, JsonSchema)]
pub struct RemoveComponentArgs {
    /// Name of the target GameObject.
    pub game_object_name: String,
    /// Component type name to remove.
    pub component_type: String,
}
