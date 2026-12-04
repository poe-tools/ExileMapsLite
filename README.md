# ExileMapsLite

POE2 atlas overlay for ExileCore2. Draws nodes, connection curves and node content - nothing else. Extra features (waypoints, tours, exports) live in separate plugins that use the bridge below.

## Modes

| Mode | Draws |
|---|---|
| Performance | straight lines, flat circles, content pips |
| Graphical | the game's own connection curves, outlined nodes and pips |

## PluginBridge exports

| Name | Type | Returns |
|---|---|---|
| `ExileMapsLite.NodeScreenPos` | `Func<Vector2i, Vector2?>` | screen position of the node at that atlas coordinate this frame, null when the atlas is closed or the node is unknown |

```csharp
var nodeScreenPos = GameController.PluginBridge.GetMethod<Func<Vector2i, Vector2?>>("ExileMapsLite.NodeScreenPos");
```

The delegate type has to match exactly or `GetMethod` returns null.
