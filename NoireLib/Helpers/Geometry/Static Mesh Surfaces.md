# Static mesh surfaces

`StaticMeshSurfaceHelper.Cast` intersects a world-space ray with explicitly supplied indexed mesh ranges. It does not read the renderer, determine the active LOD, or identify the draw that wrote a pixel.

```csharp
if (!IndexedSurfaceMesh.TryCreate(positions, indices, out var mesh) ||
    !SurfacePlacement.TryCreate(mesh, modelToWorld, out var placement))
    return;

var result = StaticMeshSurfaceHelper.Cast(origin, direction, placement, out var first, out var second);
if (result.Status != SurfaceTraceStatus.Complete || result.Written == 0)
    return;

var local = first.LocalPoint;
var abc = first.Barycentric;
```

- Prepare each mesh snapshot and affine placement once. A changed pose or model requires an updated input. Pass `firstTriangle` when the index span starts partway through the source mesh.
- For multiple placements, supply a placement span and a hit buffer. Only the first `Written` entries are valid, ordered by world distance, then placement index and original triangle ordinal. `TotalHits` includes intersections beyond the buffer.
- Adjacent edges, overlapping triangles and duplicate instances can return multiple candidates at the same point. Equal-distance ordering is a tie-breaker, not visibility evidence. A caller that needs every candidate must check `IsTruncated`.
- `near` and `far` are inclusive world distances. Placement and triangle budgets fail without partial results. The triangle budget counts only ranges whose bounds intersect the ray.
