namespace OrthoPlanner.Core.Imaging.MetalArtifact;

/// <summary>Parameters of the metal-artifact "anti-spike" filter.</summary>
public sealed record MarOptions(
    short BoneThresholdHu = 400,
    short MetalThresholdHu = 3000,
    int MinMetalComponentVoxels = 20,
    double MaxSpikeThicknessMm = 1.2,   // diameter of the spherical structuring element
    double WorkRadiusMm = 10.0,         // in-plane distance from metal
    int MinFragmentVoxels = 500,
    short SpikeReplacementHu = 100);

/// <summary>
/// Sparse list of voxels changed by the filter. Apply writes NewValues, Revert writes
/// OriginalValues, so the volume never needs a second full copy in memory.
/// </summary>
public sealed class MarResult
{
    public bool MetalFound { get; init; }
    public int MetalSliceCount { get; init; }          // slices (z) containing at least one metal voxel
    public int[] ChangedIndices { get; init; } = [];   // linear voxel indices modified (sorted)
    public short[] OriginalValues { get; init; } = []; // value before MAR, same order
    public short[] NewValues { get; init; } = [];      // value after MAR, same order
}

/// <summary>
/// Removes thin bone-threshold "spikes" (metal streaks) near metal, in a work zone defined
/// in mm. Plain CPU code; all heavy work is limited to a bounding box around the metal.
/// </summary>
public static class MetalArtifactReduction
{
    /// <summary>Computes the MAR changes WITHOUT modifying the input volume.</summary>
    public static MarResult Compute(VolumeData volume, MarOptions options,
        Action<double>? progress = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(volume);
        ArgumentNullException.ThrowIfNull(options);
        ValidateInputs(volume, options);

        var grid = new Grid(volume.Width, volume.Height, volume.Depth);
        double sx = volume.Spacing[0], sy = volume.Spacing[1];
        short[] voxels = volume.Voxels;

        // Step 1: metal mask, 6-connected components >= MinMetalComponentVoxels
        var metal = FindMetal(voxels, grid, options.MetalThresholdHu, options.MinMetalComponentVoxels, ct);
        progress?.Invoke(0.25);
        ct.ThrowIfCancellationRequested();
        if (metal.SliceCount == 0)
            return new MarResult { MetalFound = false };

        // Steps 2-3: Z-dilated metal and in-plane work zone. The zone can only lie inside
        // this block, and so can every voxel the opening touches (opening ⊆ A ⊆ zone).
        var block = Block.Around(metal, grid,
            (int)Math.Ceiling(options.WorkRadiusMm / sx),
            (int)Math.Ceiling(options.WorkRadiusMm / sy));
        bool[] metalB = block.ExtractBits(metal.Bits, grid);
        bool[] zone = BuildWorkZone(metalB, block, sx, sy, options.WorkRadiusMm);
        progress?.Invoke(0.45);
        ct.ThrowIfCancellationRequested();

        // Steps 4-5: bone, A = bone AND zone, anisotropic opening of A
        bool[] bone = block.Threshold(voxels, grid, options.BoneThresholdHu);
        bool[] a = new bool[block.Length];
        for (int i = 0; i < a.Length; i++) a[i] = bone[i] && zone[i];
        var sphere = StructuringElementOffsets(volume.Spacing, options.MaxSpikeThicknessMm);
        bool[] opened = Open(a, block, sphere);
        progress?.Invoke(0.65);
        ct.ThrowIfCancellationRequested();

        // Step 6: C = (bone AND NOT zone) OR opened OR (bone AND metal)
        bool[] cleaned = new bool[block.Length];
        for (int i = 0; i < cleaned.Length; i++)
            cleaned[i] = bone[i] && (!zone[i] || opened[i] || metalB[i]);

        // Step 7: drop small components of C that touch the zone
        List<int> removedOutsideBlock = RemoveSmallZoneFragments(
            voxels, grid, block, cleaned, zone, options.BoneThresholdHu, options.MinFragmentVoxels, ct);
        progress?.Invoke(0.9);
        ct.ThrowIfCancellationRequested();

        // Steps 8-9: spikes = bone AND NOT C
        var result = CollectChanges(voxels, grid, block, bone, cleaned, removedOutsideBlock,
            options.SpikeReplacementHu, metal.SliceCount);
        progress?.Invoke(1.0);
        return result;
    }

    /// <summary>Writes NewValues into volume.Voxels (MAR ON). Calls volume.ComputeMinMax().</summary>
    public static void Apply(VolumeData volume, MarResult result) =>
        WriteValues(volume, result, useNewValues: true);

    /// <summary>Writes OriginalValues back into volume.Voxels (MAR OFF). Calls volume.ComputeMinMax().</summary>
    public static void Revert(VolumeData volume, MarResult result) =>
        WriteValues(volume, result, useNewValues: false);

    /// <summary>
    /// Offsets (dx, dy, dz) of the spherical structuring element of the given diameter in mm:
    /// (dx*sx)² + (dy*sy)² + (dz*sz)² &lt;= r². Exposed for diagnostics and tests.
    /// </summary>
    public static IReadOnlyList<(int Dx, int Dy, int Dz)> StructuringElementOffsets(
        double[] spacingMm, double diameterMm)
    {
        ArgumentNullException.ThrowIfNull(spacingMm);
        double r = diameterMm / 2.0, r2 = r * r;
        int rx = (int)Math.Floor(r / spacingMm[0]);
        int ry = (int)Math.Floor(r / spacingMm[1]);
        int rz = (int)Math.Floor(r / spacingMm[2]);

        var offsets = new List<(int, int, int)>();
        for (int dz = -rz; dz <= rz; dz++)
        for (int dy = -ry; dy <= ry; dy++)
        for (int dx = -rx; dx <= rx; dx++)
        {
            double ex = dx * spacingMm[0], ey = dy * spacingMm[1], ez = dz * spacingMm[2];
            if (ex * ex + ey * ey + ez * ez <= r2) offsets.Add((dx, dy, dz));
        }
        return offsets;
    }

    // ── Validation ──────────────────────────────────────────────────────────

    private static void ValidateInputs(VolumeData volume, MarOptions o)
    {
        if (volume.Width <= 0 || volume.Height <= 0 || volume.Depth <= 0)
            throw new ArgumentException("Volume dimensions must be positive.", nameof(volume));
        if (volume.Voxels.Length != volume.Width * volume.Height * volume.Depth)
            throw new ArgumentException("Voxel array length does not match volume dimensions.", nameof(volume));
        if (volume.Spacing is not { Length: 3 } || volume.Spacing.Any(s => !(s > 0) || !double.IsFinite(s)))
            throw new ArgumentException("Volume spacing must be three positive finite values (mm).", nameof(volume));
        if (o.MinMetalComponentVoxels < 1)
            throw new ArgumentOutOfRangeException(nameof(o), "MinMetalComponentVoxels must be >= 1.");
        if (!(o.MaxSpikeThicknessMm > 0) || !double.IsFinite(o.MaxSpikeThicknessMm))
            throw new ArgumentOutOfRangeException(nameof(o), "MaxSpikeThicknessMm must be positive.");
        if (!(o.WorkRadiusMm >= 0) || !double.IsFinite(o.WorkRadiusMm))
            throw new ArgumentOutOfRangeException(nameof(o), "WorkRadiusMm must be >= 0.");
        if (o.MinFragmentVoxels < 0)
            throw new ArgumentOutOfRangeException(nameof(o), "MinFragmentVoxels must be >= 0.");
    }

    private static void WriteValues(VolumeData volume, MarResult result, bool useNewValues)
    {
        ArgumentNullException.ThrowIfNull(volume);
        ArgumentNullException.ThrowIfNull(result);
        int n = result.ChangedIndices.Length;
        if (result.OriginalValues.Length != n || result.NewValues.Length != n)
            throw new ArgumentException("MarResult arrays have inconsistent lengths.", nameof(result));

        short[] voxels = volume.Voxels;
        short[] source = useNewValues ? result.NewValues : result.OriginalValues;
        foreach (int idx in result.ChangedIndices)
            if ((uint)idx >= (uint)voxels.Length)
                throw new ArgumentException($"MarResult index {idx} is outside the volume.", nameof(result));

        for (int i = 0; i < n; i++)
            voxels[result.ChangedIndices[i]] = source[i];
        volume.ComputeMinMax();
    }

    // ── Step 1: metal components ────────────────────────────────────────────

    private static MetalInfo FindMetal(short[] voxels, Grid g, short threshold, int minVoxels, CancellationToken ct)
    {
        var visited = Bits.Create(g.Length);
        var kept = Bits.Create(g.Length);
        var sliceHasMetal = new bool[g.D];
        var comp = new List<int>();
        var stack = new Stack<int>();
        int minX = int.MaxValue, minY = int.MaxValue, minZ = int.MaxValue, maxX = -1, maxY = -1, maxZ = -1;
        bool IsMetal(int i) => voxels[i] >= threshold;

        for (int i = 0; i < g.Length; i++)
        {
            if (voxels[i] < threshold || Bits.Get(visited, i)) continue;
            if ((i & 0xFFFFF) == 0) ct.ThrowIfCancellationRequested();

            comp.Clear();
            FloodFill(i, IsMetal, visited, g, comp, int.MaxValue, stack);
            if (comp.Count < minVoxels) continue;

            foreach (int j in comp)
            {
                Bits.Set(kept, j);
                g.Decompose(j, out int x, out int y, out int z);
                sliceHasMetal[z] = true;
                minX = Math.Min(minX, x); maxX = Math.Max(maxX, x);
                minY = Math.Min(minY, y); maxY = Math.Max(maxY, y);
                minZ = Math.Min(minZ, z); maxZ = Math.Max(maxZ, z);
            }
        }

        int sliceCount = sliceHasMetal.Count(b => b);
        return new MetalInfo(kept, sliceCount, minX, minY, minZ, maxX, maxY, maxZ);
    }

    // ── Steps 2-3: Z-dilated metal → in-plane work zone ─────────────────────

    private static bool[] BuildWorkZone(bool[] metalB, Block b, double sx, double sy, double radiusMm)
    {
        var disk = DiskOffsets(sx, sy, radiusMm);
        var zone = new bool[b.Length];
        int plane = b.Plane;

        Parallel.For(0, b.BD, lz =>
        {
            // metZ for this slice = metal in slices lz-1, lz, lz+1 (out of range = false)
            var metZ = new bool[plane];
            for (int dz = -1; dz <= 1; dz++)
            {
                int z2 = lz + dz;
                if (z2 < 0 || z2 >= b.BD) continue;
                int off2 = z2 * plane;
                for (int i = 0; i < plane; i++) metZ[i] |= metalB[off2 + i];
            }

            // The nearest metZ pixel to any outside pixel is always a 4-boundary pixel,
            // so scattering the exact elliptical disk from boundary pixels gives d <= R exactly.
            int off = lz * plane;
            for (int y = 0; y < b.BH; y++)
            for (int x = 0; x < b.BW; x++)
            {
                int i = x + y * b.BW;
                if (!metZ[i]) continue;
                zone[off + i] = true;
                bool boundary = x == 0 || !metZ[i - 1] || x == b.BW - 1 || !metZ[i + 1]
                             || y == 0 || !metZ[i - b.BW] || y == b.BH - 1 || !metZ[i + b.BW];
                if (!boundary) continue;

                foreach (var (dx, dy) in disk)
                {
                    int nx = x + dx, ny = y + dy;
                    if (nx < 0 || nx >= b.BW || ny < 0 || ny >= b.BH) continue;
                    zone[off + nx + ny * b.BW] = true;
                }
            }
        });
        return zone;
    }

    private static List<(int Dx, int Dy)> DiskOffsets(double sx, double sy, double radiusMm)
    {
        int rx = (int)Math.Floor(radiusMm / sx), ry = (int)Math.Floor(radiusMm / sy);
        double r2 = radiusMm * radiusMm;
        var offsets = new List<(int, int)>();
        for (int dy = -ry; dy <= ry; dy++)
        for (int dx = -rx; dx <= rx; dx++)
        {
            double ex = dx * sx, ey = dy * sy;
            if (ex * ex + ey * ey <= r2) offsets.Add((dx, dy));
        }
        return offsets;
    }

    // ── Step 5: opening with the anisotropic sphere ─────────────────────────

    private static bool[] Open(bool[] a, Block b, IReadOnlyList<(int Dx, int Dy, int Dz)> s)
    {
        // Voxels outside the block are outside the zone, so A = 0 there (same as out-of-volume).
        var eroded = new bool[b.Length];
        Parallel.For(0, b.BD, z =>
        {
            for (int y = 0; y < b.BH; y++)
            for (int x = 0; x < b.BW; x++)
            {
                int li = b.Local(x, y, z);
                if (!a[li]) continue;
                bool keep = true;
                foreach (var (dx, dy, dz) in s)
                {
                    if (!b.TryLocal(x + dx, y + dy, z + dz, out int n) || !a[n]) { keep = false; break; }
                }
                eroded[li] = keep;
            }
        });

        // Opening ⊆ A (S is symmetric and contains the origin), so only A voxels need checking.
        var opened = new bool[b.Length];
        Parallel.For(0, b.BD, z =>
        {
            for (int y = 0; y < b.BH; y++)
            for (int x = 0; x < b.BW; x++)
            {
                int li = b.Local(x, y, z);
                if (!a[li]) continue;
                foreach (var (dx, dy, dz) in s)
                {
                    if (b.TryLocal(x + dx, y + dy, z + dz, out int n) && eroded[n]) { opened[li] = true; break; }
                }
            }
        });
        return opened;
    }

    // ── Step 7: small fragments touching the zone ───────────────────────────

    /// <summary>
    /// Removes (in place, from <paramref name="cleaned"/>) every 6-connected component of C with
    /// fewer than <paramref name="minFragment"/> voxels that contains a zone voxel. Components may
    /// leave the block (where C = bone); removed voxels outside the block are returned.
    /// </summary>
    private static List<int> RemoveSmallZoneFragments(short[] voxels, Grid g, Block b,
        bool[] cleaned, bool[] zone, short boneHu, int minFragment, CancellationToken ct)
    {
        var removedOutside = new List<int>();
        if (minFragment <= 0) return removedOutside;

        var visited = Bits.Create(g.Length);
        var comp = new List<int>();
        var stack = new Stack<int>();
        bool InC(int gi)
        {
            g.Decompose(gi, out int x, out int y, out int z);
            return b.TryLocalFromGlobal(x, y, z, out int li) ? cleaned[li] : voxels[gi] >= boneHu;
        }

        for (int lz = 0; lz < b.BD; lz++)
        {
            ct.ThrowIfCancellationRequested();
            for (int ly = 0; ly < b.BH; ly++)
            for (int lx = 0; lx < b.BW; lx++)
            {
                int li = b.Local(lx, ly, lz);
                if (!zone[li] || !cleaned[li]) continue;
                int gi = b.ToGlobal(lx, ly, lz, g);
                if (Bits.Get(visited, gi)) continue;

                comp.Clear();
                int size = FloodFill(gi, InC, visited, g, comp, minFragment, stack);
                if (size >= minFragment) continue;

                // Components are disjoint, so clearing this one cannot affect later fills.
                foreach (int j in comp)
                {
                    g.Decompose(j, out int x, out int y, out int z);
                    if (b.TryLocalFromGlobal(x, y, z, out int lj)) cleaned[lj] = false;
                    else removedOutside.Add(j);
                }
            }
        }
        return removedOutside;
    }

    // ── Step 8: spikes → sparse change list ─────────────────────────────────

    private static MarResult CollectChanges(short[] voxels, Grid g, Block b, bool[] bone, bool[] cleaned,
        List<int> removedOutside, short replacementHu, int metalSliceCount)
    {
        var spikes = new List<int>(removedOutside);
        for (int lz = 0; lz < b.BD; lz++)
        for (int ly = 0; ly < b.BH; ly++)
        for (int lx = 0; lx < b.BW; lx++)
        {
            int li = b.Local(lx, ly, lz);
            if (bone[li] && !cleaned[li]) spikes.Add(b.ToGlobal(lx, ly, lz, g));
        }
        spikes.Sort();

        var indices = new List<int>(spikes.Count);
        var originals = new List<short>(spikes.Count);
        var news = new List<short>(spikes.Count);
        foreach (int gi in spikes)
        {
            short orig = voxels[gi];
            short repl = Math.Min(orig, replacementHu);
            if (repl == orig) continue;
            indices.Add(gi); originals.Add(orig); news.Add(repl);
        }

        return new MarResult
        {
            MetalFound = true,
            MetalSliceCount = metalSliceCount,
            ChangedIndices = indices.ToArray(),
            OriginalValues = originals.ToArray(),
            NewValues = news.ToArray()
        };
    }

    // ── Shared helpers ──────────────────────────────────────────────────────

    /// <summary>6-connected flood fill. Returns component size; stores up to storeLimit indices.</summary>
    private static int FloodFill(int seed, Func<int, bool> inSet, ulong[] visited, Grid g,
        List<int> store, int storeLimit, Stack<int> stack)
    {
        int size = 0;
        Bits.Set(visited, seed);
        stack.Push(seed);
        while (stack.Count > 0)
        {
            int i = stack.Pop();
            size++;
            if (store.Count < storeLimit) store.Add(i);
            g.Decompose(i, out int x, out int y, out int z);
            if (x > 0)       Visit(i - 1, inSet, visited, stack);
            if (x < g.W - 1) Visit(i + 1, inSet, visited, stack);
            if (y > 0)       Visit(i - g.W, inSet, visited, stack);
            if (y < g.H - 1) Visit(i + g.W, inSet, visited, stack);
            if (z > 0)       Visit(i - g.Plane, inSet, visited, stack);
            if (z < g.D - 1) Visit(i + g.Plane, inSet, visited, stack);
        }
        return size;
    }

    private static void Visit(int n, Func<int, bool> inSet, ulong[] visited, Stack<int> stack)
    {
        if (Bits.Get(visited, n) || !inSet(n)) return;
        Bits.Set(visited, n);
        stack.Push(n);
    }

    private readonly record struct Grid(int W, int H, int D)
    {
        public int Plane => W * H;
        public int Length => W * H * D;

        public void Decompose(int i, out int x, out int y, out int z)
        {
            z = i / Plane;
            int rem = i - z * Plane;
            y = rem / W;
            x = rem - y * W;
        }
    }

    private sealed record MetalInfo(ulong[] Bits, int SliceCount,
        int MinX, int MinY, int MinZ, int MaxX, int MaxY, int MaxZ);

    /// <summary>Axis-aligned sub-volume (local coordinates) around the metal plus the work radius.</summary>
    private readonly record struct Block(int X0, int Y0, int Z0, int BW, int BH, int BD)
    {
        public int Plane => BW * BH;
        public int Length => BW * BH * BD;

        public static Block Around(MetalInfo m, Grid g, int marginX, int marginY)
        {
            int x0 = Math.Max(0, m.MinX - marginX), x1 = Math.Min(g.W - 1, m.MaxX + marginX);
            int y0 = Math.Max(0, m.MinY - marginY), y1 = Math.Min(g.H - 1, m.MaxY + marginY);
            int z0 = Math.Max(0, m.MinZ - 1),       z1 = Math.Min(g.D - 1, m.MaxZ + 1);
            return new Block(x0, y0, z0, x1 - x0 + 1, y1 - y0 + 1, z1 - z0 + 1);
        }

        public int Local(int lx, int ly, int lz) => lx + ly * BW + lz * Plane;

        public bool TryLocal(int lx, int ly, int lz, out int li)
        {
            bool inside = lx >= 0 && lx < BW && ly >= 0 && ly < BH && lz >= 0 && lz < BD;
            li = inside ? Local(lx, ly, lz) : -1;
            return inside;
        }

        public bool TryLocalFromGlobal(int x, int y, int z, out int li) =>
            TryLocal(x - X0, y - Y0, z - Z0, out li);

        public int ToGlobal(int lx, int ly, int lz, Grid g) =>
            (lx + X0) + (ly + Y0) * g.W + (lz + Z0) * g.Plane;

        public bool[] ExtractBits(ulong[] bits, Grid g)
        {
            var block = this;
            var result = new bool[Length];
            Parallel.For(0, BD, lz =>
            {
                for (int ly = 0; ly < block.BH; ly++)
                for (int lx = 0; lx < block.BW; lx++)
                    result[block.Local(lx, ly, lz)] = MetalArtifactReduction.Bits.Get(bits, block.ToGlobal(lx, ly, lz, g));
            });
            return result;
        }

        public bool[] Threshold(short[] voxels, Grid g, short threshold)
        {
            var block = this;
            var result = new bool[Length];
            Parallel.For(0, BD, lz =>
            {
                for (int ly = 0; ly < block.BH; ly++)
                for (int lx = 0; lx < block.BW; lx++)
                    result[block.Local(lx, ly, lz)] = voxels[block.ToGlobal(lx, ly, lz, g)] >= threshold;
            });
            return result;
        }
    }

    /// <summary>Compact bitset over the full volume (1 bit per voxel, ~10 MB at 512×512×306).</summary>
    private static class Bits
    {
        public static ulong[] Create(int length) => new ulong[(length + 63) / 64];
        public static bool Get(ulong[] b, int i) => (b[i >> 6] & (1UL << (i & 63))) != 0;
        public static void Set(ulong[] b, int i) => b[i >> 6] |= 1UL << (i & 63);
    }
}
