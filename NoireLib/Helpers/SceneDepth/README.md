# Helper Documentation : SceneDepthHelper

`NoireLib.Helpers` | Game framework thread | Windows D3D11

```csharp
var result = await SceneDepthHelper.ReadAtCursorAsync(cancellationToken);
if (result.Observation is { } sample)
    UseStoredDepth(sample.Texel, sample.RawD24);
```

| Call | Source |
| --- | --- |
| `ReadAtCursorAsync(token)` | Physical game client pixel captured on entry; it must still match at copy submission. |
| `ReadTexelAsync(x, y, token)` | Explicit zero-based native texture index; no cursor, focus or display-coordinate conversion. |

Both return `Task<SceneDepthReadResult>`. Call from the framework thread; never block waiting for a GPU read. Use `AsyncHelper` before accessing game state from a continuation without a framework synchronization context. No game state is changed. Each accepted request makes at most one bounded full-resource copy and maps it without waiting on the GPU. Use for occasional samples, not per-frame picking. A second caller receives `Busy`. The request ends on cancellation, resize, logout, territory change, library disposal, or after at most eight Map attempts or 250 ms. The deadline also runs when the UI is hidden.

`Observed` means a D24 code from `RenderTargetManager.DepthStencil` at a UI draw. A depth endpoint can be a clear value. The UI counter is not a world frame; the depth is not a distance. It supplies no object, triangle, material, camera, world point or displayed-pixel ownership. UI or transparent content may appear in front of it. The normalized value is `RawD24 / 16777215d`.

Native cursor matching requires a foreground, per-monitor-aware game window; a visible unsuppressed system cursor; unchanged client geometry; and agreement between physical, ImGui, device, swap-chain and active/allocated depth extents. A scale, crop or ambiguous mapping is rejected, never guessed. Identical extents establish matching indices, not proof of the executed world viewport or post-processing.

Only supported single-sample, single-layer D24/S8 resources (typed or typeless) up to 64 MiB of texels are copied. There is no depth hook, persistent GPU capture, input interception or network access.
