using System.Collections.Generic;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Profiling;
using UnityEngine;
using Random = UnityEngine.Random; // Unity.MathematicsにもRandomがあるので、こちらを使うと明示する

namespace ChaosHotel.Physics.Fracture
{
    // 3Dボロノイ分割の準備(種の置き方と、各セルを作る平面)
    // 衝突点の周りに「種」を偏らせて散らし、各種に一番近い領域(=ボロノイセル)ごとに元メッシュを切り出す
    // セルは「他の種との垂直二等分面」の交差なので必ず凸。組み合わせると元の形にぴったり戻る
    public static class VoronoiFracture
    {
        // 種を作る。1つ目は衝突点そのもの、残りは衝突点の周りに偏らせる(近いほど密=細かく割れる)
        public static List<Vector3> GenerateSeeds(Vector3 impactPoint, Bounds bounds, int count)
        {
            float maxDist = bounds.size.magnitude * 0.6f;
            var seeds = new List<Vector3> { ClampToBounds(impactPoint, bounds) };
            for (int i = 1; i < count; i++)
            {
                Vector3 p = impactPoint + Random.onUnitSphere * (maxDist * Mathf.Pow(Random.value, 1.5f));
                seeds.Add(ClampToBounds(p, bounds));
            }
            return seeds;
        }

        // 欠ける壊れ方の種。外れる範囲(衝突点から半径 chipRadius)の周りに集めて、穴の縁が細かい形になるようにする
        //   1つ目は衝突点、残りは半径 1.5 × chipRadius の球の中に一様に散らす(物体の外形の外に出た点は、引き直すか外形に寄せる)
        // 球の縁のセルは、そこから物体の奥まで大きく伸びる(=残る塊になる)。範囲の中心に近いセルだけが外れる
        public static List<Vector3> GenerateChipSeeds(Vector3 impactPoint, Bounds bounds, int count, float chipRadius)
        {
            float spread = chipRadius * 1.5f;
            var seeds = new List<Vector3> { ClampToBounds(impactPoint, bounds) };
            for (int i = 1; i < count; i++)
            {
                Vector3 p = impactPoint;
                for (int attempt = 0; attempt < 8; attempt++)
                {
                    p = impactPoint + Random.insideUnitSphere * spread;
                    if (bounds.Contains(p)) break;
                }
                seeds.Add(ClampToBounds(p, bounds));
            }
            return seeds;
        }

        // 木目の向き = 物体の一番長い辺の向き(板なら長さ方向、柱なら縦方向)。ワールド座標の単位ベクトルで返す
        public static Vector3 GetGrainAxis(Transform transform, Mesh mesh)
        {
            Vector3 size = Vector3.Scale(mesh.bounds.size, transform.lossyScale);
            size = new Vector3(Mathf.Abs(size.x), Mathf.Abs(size.y), Mathf.Abs(size.z));
            if (size.x >= size.y && size.x >= size.z) return transform.right;
            if (size.y >= size.z) return transform.up;
            return transform.forward;
        }

        // seeds[cellIndex]のセルを作る平面を planes に入れる: 外形のバウンディングボックス6面 + 他の全ての種との垂直二等分面
        // 平面は xyz=外向きの法線、w=距離。内側は dot(p, n) <= w
        // owners には planes と同じ順番で「その平面がどの種との二等分面か」を入れる(箱の面は -1)。隣のセルを知るのに使う
        //
        // 木目に沿って細長く割る仕組み: 木目の方向だけ縮めた空間で二等分面を求めて、元の空間に戻す。
        // 縮めた空間で普通の形のセルは、元に戻すと木目方向に引き伸ばされて細長くなる。
        // 縮める変換Pは線形なので、境界面は平面のまま(ジョブ側は普通の平面として扱えばよい)
        public static void BuildCellPlanes(List<Vector3> seeds, int cellIndex, Bounds bounds, Vector3 grainAxis, float grainStretch,
            List<float4> planes, List<int> owners)
        {
            planes.Clear();
            owners.Clear();
            AddBoundsPlanes(planes, bounds);
            for (int i = 0; i < planes.Count; i++) owners.Add(-1);

            float squash = 1f / Mathf.Max(1f, grainStretch); // 木目方向の縮め具合(1なら変形なし=普通のボロノイ)
            Vector3 g = grainAxis.normalized;
            Vector3 Squash(Vector3 x) => x + (squash - 1f) * Vector3.Dot(g, x) * g;

            Vector3 self = Squash(seeds[cellIndex]);
            for (int o = 0; o < seeds.Count; o++)
            {
                if (o == cellIndex) continue;
                Vector3 other = Squash(seeds[o]);
                Vector3 diff = other - self;
                if (diff.sqrMagnitude < 1e-8f) continue; // 種が重なってたら無視

                // 縮めた空間での二等分面: ns・P(x) <= ds
                Vector3 ns = diff.normalized;
                float ds = Vector3.Dot((self + other) * 0.5f, ns);

                // 元の空間に戻す: Pは対称行列なので (P ns)・x <= ds。法線を単位長さに揃える
                Vector3 nw = Squash(ns);
                float len = nw.magnitude;
                planes.Add(new float4(nw.x / len, nw.y / len, nw.z / len, ds / len));
                owners.Add(o);
            }
        }

        // 元の外形を囲むバウンディングボックスの6面(少しだけ余裕を持たせる)
        static void AddBoundsPlanes(List<float4> planes, Bounds bounds)
        {
            Vector3 min = bounds.min, max = bounds.max;
            planes.Add(new float4( 1f,  0f,  0f,   max.x + 0.01f));
            planes.Add(new float4(-1f,  0f,  0f, -(min.x - 0.01f)));
            planes.Add(new float4( 0f,  1f,  0f,   max.y + 0.01f));
            planes.Add(new float4( 0f, -1f,  0f, -(min.y - 0.01f)));
            planes.Add(new float4( 0f,  0f,  1f,   max.z + 0.01f));
            planes.Add(new float4( 0f,  0f, -1f, -(min.z - 0.01f)));
        }

        static Vector3 ClampToBounds(Vector3 p, Bounds bounds)
        {
            Vector3 min = bounds.min, max = bounds.max;
            return new Vector3(Mathf.Clamp(p.x, min.x, max.x), Mathf.Clamp(p.y, min.y, max.y), Mathf.Clamp(p.z, min.z, max.z));
        }
    }

    // ボロノイ分割1回分の計算と、その後片付け
    // 割る物は「凸の塊(ソース)の集まり」として受け取る。元の物体はメッシュ全体を1つのソースとして渡し、
    // 欠けて残った塊・破片は覚えている凸の塊(ConvexCell)を1個ずつソースとして渡す
    // ジョブは「種のセル1個 × ソース1個」ごとに1個(= 切れ端1個)。どれも凸 ∩ 凸 なので結果も凸になり、切り口の作り方の前提が崩れない
    // ネイティブメモリを抱えているので、終わったら(または途中で物体が消えたら)必ずDisposeする
    public sealed class VoronoiFractureTask : System.IDisposable
    {
        // 切れ端1個分(種のセル cell ∩ ソース source)のジョブの出力
        struct Slice
        {
            public int cell;
            public int source;
            public NativeList<FractureVertex> surface;   // ソースの面のうちセルに残った部分(face の印付き)
            public NativeList<FractureVertex> caps;      // 新しくできた切り口
            public NativeList<int> neighbors;            // 切り口を共有している隣のセル(種の番号)
            public NativeList<int2> capOwners;           // 切り口1枚ごとの (向こうのセル, 頂点数)
        }

        // 欠ける壊れ方の指定。衝突点から radius 以内に中心があるセルだけを外し、残りは塊としてまとめる
        public struct ChipRequest
        {
            public Vector3 impactPoint;
            public float radius;
        }

        readonly List<NativeArray<FractureVertex>> sources = new List<NativeArray<FractureVertex>>();
        readonly List<NativeArray<float4>> cellPlanes = new List<NativeArray<float4>>();
        readonly List<NativeArray<int>> cellOwners = new List<NativeArray<int>>();
        readonly List<Slice> slices = new List<Slice>();
        int cellCount;
        JobHandle handle;
        bool disposed;

        public bool IsCompleted => handle.IsCompleted;

        // 元の物体用: メッシュ全体を1つのソースにする(face は全部「元の表面」)
        public void Schedule(FractureVertex[] worldVertices, int[] triangleIndices, List<Vector3> seeds, Bounds bounds,
            Vector3 grainAxis, float grainStretch)
        {
            var whole = FractureMeshUtility.BuildTriangleArray(worldVertices, triangleIndices, Allocator.Persistent);
            Schedule(new List<NativeArray<FractureVertex>> { whole }, seeds, bounds, grainAxis, grainStretch);
        }

        // 凸の塊の集まり用: 各ソースは閉じた凸の立体の三角形(ワールド座標、3頂点で1つ)。所有権はこのタスクに移る
        public void Schedule(List<NativeArray<FractureVertex>> sourceTriangles, List<Vector3> seeds, Bounds bounds,
            Vector3 grainAxis, float grainStretch)
        {
            sources.AddRange(sourceTriangles);
            cellCount = seeds.Count;

            var handles = new NativeArray<JobHandle>(seeds.Count * sources.Count, Allocator.Temp);
            var planeList = new List<float4>();
            var ownerList = new List<int>();
            int h = 0;

            for (int c = 0; c < seeds.Count; c++)
            {
                // セルの平面はソースによらず同じなので1回だけ作り、そのセルの全ジョブで読み取り専用で共有する
                VoronoiFracture.BuildCellPlanes(seeds, c, bounds, grainAxis, grainStretch, planeList, ownerList);
                var planes = new NativeArray<float4>(planeList.ToArray(), Allocator.Persistent);
                var owners = new NativeArray<int>(ownerList.ToArray(), Allocator.Persistent);
                cellPlanes.Add(planes);
                cellOwners.Add(owners);

                for (int s = 0; s < sources.Count; s++)
                {
                    var slice = new Slice
                    {
                        cell = c,
                        source = s,
                        surface = new NativeList<FractureVertex>(64, Allocator.Persistent),
                        caps = new NativeList<FractureVertex>(64, Allocator.Persistent),
                        neighbors = new NativeList<int>(8, Allocator.Persistent),
                        capOwners = new NativeList<int2>(16, Allocator.Persistent),
                    };
                    slices.Add(slice);

                    handles[h++] = new FractureCellJob
                    {
                        triangles = sources[s],
                        cellPlanes = planes,
                        planeOwners = owners,
                        meshCenter = bounds.center,
                        meshExtent = bounds.size.magnitude + 1f,
                        outVertices = slice.surface,
                        outCapVertices = slice.caps,
                        outNeighbors = slice.neighbors,
                        outCapOwners = slice.capOwners,
                    }.Schedule();
                }
            }

            handle = JobHandle.CombineDependencies(handles);
            handles.Dispose();
            JobHandle.ScheduleBatchedJobs(); // すぐにワーカースレッドで走り始めさせる
        }

        public List<FracturePiece> Complete(float totalVolume, float minFragmentVolume, Matrix4x4 worldToSolid) =>
            Complete(totalVolume, minFragmentVolume, worldToSolid, null, out _);

        // 計算の完了を待って、破片(と欠ける時は残った塊)を作る(Meshの作成はメインスレッドでしかできない)
        //   chip を渡すと欠ける壊れ方: 衝突点から chip.radius 以内に中心があるセル(と衝突点のセル)だけを破片として返し、
        //   残りのセルは「切り口でつながっている塊」ごとに1つの FracturePart にまとめて parts に返す
        //   残るセルが無ければ(範囲が物体全体を覆った)、全部が破片になり parts は空
        // 小さすぎるセルは捨てる。割合だけで判定すると、ホテルの壁のような大きい物の「小さい破片」が人より大きくなるので、絶対的な体積でも判定する
        // worldToSolid: 割れた瞬間のワールド座標 → 元の物体の座標(立体テクスチャ用。→ FractureMeshUtility.SolidUVChannel)
        public List<FracturePiece> Complete(float totalVolume, float minFragmentVolume, Matrix4x4 worldToSolid,
            ChipRequest? chip, out List<FracturePart> parts)
        {
            handle.Complete();
            parts = new List<FracturePart>();

            // 1. 中身のある切れ端と、セルごとの体積・重心・隣
            var sliceAt = new Dictionary<long, int>(); // (セル, ソース) → slices の番号
            var cellSlices = new List<int>[cellCount];
            var cellVolume = new float[cellCount];
            var cellCenter = new Vector3[cellCount];
            var measure = new List<FractureVertex>();
            for (int i = 0; i < slices.Count; i++)
            {
                var slice = slices[i];
                if (slice.surface.Length + slice.caps.Length < 3) continue; // このセルにこのソースが無かった
                measure.Clear();
                for (int k = 0; k < slice.surface.Length; k++) measure.Add(slice.surface[k]);
                for (int k = 0; k < slice.caps.Length; k++) measure.Add(slice.caps[k]);
                ConvexBodyBuilder.MeasureConvex(measure, out float v, out Vector3 centroid);
                if (v < 1e-7f) continue; // 潰れた切れ端

                sliceAt[Key(slice.cell, slice.source)] = i;
                (cellSlices[slice.cell] ??= new List<int>()).Add(i);
                cellCenter[slice.cell] = (cellCenter[slice.cell] * cellVolume[slice.cell] + centroid * v) / (cellVolume[slice.cell] + v);
                cellVolume[slice.cell] += v;
            }

            var used = new List<int>();
            for (int c = 0; c < cellCount; c++)
            {
                if (cellSlices[c] == null) continue; // このセルに元メッシュが無かった(空洞部分など)
                if (cellVolume[c] < totalVolume * 0.0005f || cellVolume[c] < minFragmentVolume)
                {
                    foreach (int i in cellSlices[c]) sliceAt.Remove(Key(slices[i].cell, slices[i].source)); // 捨てたセルとの境目は「見える切り口」になる
                    continue;
                }
                used.Add(c);
            }

            // 2. 外れるセルと残るセルに分ける
            var detached = new HashSet<int>();
            if (chip.HasValue)
            {
                var request = chip.Value;
                int nearest = -1;
                float nearestDist = float.MaxValue;
                foreach (int c in used)
                {
                    float d = Vector3.Distance(cellCenter[c], request.impactPoint);
                    if (d <= request.radius || c == 0) detached.Add(c); // セル0 は衝突点の種のセル。必ず外す
                    if (d < nearestDist) { nearestDist = d; nearest = c; }
                }
                if (detached.Count == 0 && nearest >= 0) detached.Add(nearest); // 少なくとも1つは欠ける
            }
            else
            {
                foreach (int c in used) detached.Add(c);
            }

            // 3. 外れるセルは1個ずつ破片にする
            var pieces = new List<FracturePiece>();
            foreach (int c in used)
            {
                if (!detached.Contains(c)) continue;
                var body = BuildBody(new List<int> { c }, cellSlices, sliceAt, worldToSolid);
                var neighbors = new HashSet<int>();
                foreach (int i in cellSlices[c])
                    foreach (int nb in slices[i].neighbors) if (nb != c) neighbors.Add(nb);
                pieces.Add(new FracturePiece(body.mesh, body.center, body.volume)
                {
                    cell = c,
                    neighbors = new List<int>(neighbors).ToArray(),
                    convexCells = body.cells,
                    colliders = body.colliders,
                });
            }

            // 4. 残るセルを、切り口でつながっているもの同士でまとめる(幅優先でたどる)
            //    隣の情報は両側のジョブが別々に出すので、どちらか片方が「隣」と言えばつながっているとみなす
            var remaining = new HashSet<int>();
            foreach (int c in used) if (!detached.Contains(c)) remaining.Add(c);
            var adjacency = new Dictionary<int, HashSet<int>>();
            foreach (int c in remaining) adjacency[c] = new HashSet<int>();
            foreach (int c in remaining)
                foreach (int i in cellSlices[c])
                    foreach (int nb in slices[i].neighbors)
                        if (nb != c && remaining.Contains(nb)) { adjacency[c].Add(nb); adjacency[nb].Add(c); }

            var visited = new HashSet<int>();
            var queue = new Queue<int>();
            foreach (int start in remaining)
            {
                if (!visited.Add(start)) continue;
                var component = new List<int>();
                queue.Enqueue(start);
                while (queue.Count > 0)
                {
                    int u = queue.Dequeue();
                    component.Add(u);
                    foreach (int v in adjacency[u])
                        if (visited.Add(v)) queue.Enqueue(v);
                }
                var body = BuildBody(component, cellSlices, sliceAt, worldToSolid);
                parts.Add(new FracturePart
                {
                    mesh = body.mesh,
                    center = body.center,
                    volume = body.volume,
                    colliders = body.colliders,
                    convexCells = body.cells,
                });
            }

            Dispose();
            return pieces;
        }

        static long Key(int cell, int source) => ((long)cell << 32) | (uint)source;

        static readonly ProfilerMarker BuildBodyMarker = new ProfilerMarker("Chaos.Voronoi.BuildBody");

        // セルの集まりを1つの物にする。各三角形の「向こう側」を、この物の中の切れ端の番号に読み替えてから ConvexBodyBuilder に渡す
        //   ソースの面(face の印):  -1 / -2 はそのまま。0以上 = 前回の別の凸の塊 s' との境目
        //                           → 同じセルの (セル, s') の切れ端がこの物の中にあれば境目(見えない)、無ければ見える切り口
        //   新しい切り口(向こうのセル c'): 同じソースの (c', ソース) の切れ端がこの物の中にあれば境目、無ければ見える切り口
        ConvexBodyBuilder.Body BuildBody(List<int> cells, List<int>[] cellSlices, Dictionary<long, int> sliceAt, Matrix4x4 worldToSolid)
        {
            var local = new Dictionary<int, int>(); // slices の番号 → この物の中の番号
            var members = new List<int>();
            foreach (int c in cells)
                foreach (int i in cellSlices[c])
                {
                    if (!sliceAt.ContainsKey(Key(slices[i].cell, slices[i].source))) continue;
                    local[i] = members.Count;
                    members.Add(i);
                }

            int Resolve(int cell, int source)
            {
                if (sliceAt.TryGetValue(Key(cell, source), out int i) && local.TryGetValue(i, out int li)) return li;
                return FractureVertex.CutFace;
            }

            using var _ = BuildBodyMarker.Auto();
            var input = new List<ConvexBodyBuilder.Slice>(members.Count);
            foreach (int i in members)
            {
                var slice = slices[i];
                var built = new ConvexBodyBuilder.Slice();
                for (int t = 0; t + 2 < slice.surface.Length; t += 3)
                {
                    int face = slice.surface[t].face;
                    int target = face < 0 ? face : Resolve(slice.cell, face);
                    built.Add(slice.surface[t], slice.surface[t + 1], slice.surface[t + 2], target);
                }
                int offset = 0;
                foreach (var owner in slice.capOwners)
                {
                    int target = owner.x < 0 ? FractureVertex.CutFace : Resolve(owner.x, slice.source);
                    for (int t = offset; t + 2 < offset + owner.y; t += 3)
                        built.Add(slice.caps[t], slice.caps[t + 1], slice.caps[t + 2], target);
                    offset += owner.y;
                }
                input.Add(built);
            }
            return ConvexBodyBuilder.Build(input, worldToSolid);
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;

            handle.Complete(); // ジョブが使っている最中のメモリは解放できないので、先に完了を待つ
            foreach (var s in sources) if (s.IsCreated) s.Dispose();
            foreach (var p in cellPlanes) p.Dispose();
            foreach (var o in cellOwners) o.Dispose();
            foreach (var slice in slices)
            {
                slice.surface.Dispose();
                slice.caps.Dispose();
                slice.neighbors.Dispose();
                slice.capOwners.Dispose();
            }
            sources.Clear();
            cellPlanes.Clear();
            cellOwners.Clear();
            slices.Clear();
        }
    }
}
