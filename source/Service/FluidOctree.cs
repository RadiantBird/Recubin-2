namespace Recubin;

// The order array is an implicit octree traversal. Leaves stay spatially local,
// and worker ranges are cut by cell count instead of assigning one worker per octant.
internal static class FluidOctree {
    private const int LeafSize = 64;

    internal static void Reorder(VoxelCoord[] cells, int count, int[] order, int[] scratch) {
        for (int i = 0; i < count; i++) order[i] = i;
        Split(cells, order.AsSpan(0, count), scratch.AsSpan(0, count));
    }

    internal static (int Start, int End) WorkerRange(int count, int worker, int workers) =>
        (count * worker / workers, count * (worker + 1) / workers);

    private static void Split(VoxelCoord[] cells, Span<int> order, Span<int> scratch) {
        if (order.Length <= LeafSize) return;
        VoxelCoord first = cells[order[0]];
        int minX = first.X, minY = first.Y, minZ = first.Z;
        int maxX = minX, maxY = minY, maxZ = minZ;
        foreach (int index in order) {
            var point = cells[index];
            minX = Math.Min(minX, point.X);
            minY = Math.Min(minY, point.Y);
            minZ = Math.Min(minZ, point.Z);
            maxX = Math.Max(maxX, point.X);
            maxY = Math.Max(maxY, point.Y);
            maxZ = Math.Max(maxZ, point.Z);
        }
        if (minX == maxX && minY == maxY && minZ == maxZ) return;
        int x = (int)(((long)minX + maxX) >> 1);
        int y = (int)(((long)minY + maxY) >> 1);
        int z = (int)(((long)minZ + maxZ) >> 1);
        Span<int> counts = stackalloc int[8];
        Span<int> offsets = stackalloc int[8];
        counts.Clear();
        offsets[0] = 0;
        foreach (int index in order) counts[Octant(cells[index])]++;
        for (int i = 1; i < offsets.Length; i++) offsets[i] = offsets[i - 1] + counts[i - 1];
        foreach (int index in order) scratch[offsets[Octant(cells[index])]++] = index;
        scratch.CopyTo(order);
        for (int i = 0; i < counts.Length; i++) {
            int start = offsets[i] - counts[i];
            Split(cells, order.Slice(start, counts[i]), scratch.Slice(start, counts[i]));
        }

        int Octant(VoxelCoord cell) => (cell.X > x ? 1 : 0) | (cell.Y > y ? 2 : 0) | (cell.Z > z ? 4 : 0);
    }
}
