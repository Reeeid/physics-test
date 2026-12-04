using System.Collections.Generic;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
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

    // ボロノイ分割1回分の計算(セル1個につきBurstジョブ1個を並列に走らせる)と、その後片付け
    // ネイティブメモリを抱えているので、終わったら(または途中で物体が消えたら)必ずDisposeする
    public sealed class VoronoiFractureTask : System.IDisposable
    {
        // セル1個分のジョブの入出力
        struct Cell
        {
            public NativeArray<float4> planes;
            public NativeArray<int> planeOwners;
            public NativeList<FractureVertex> surface;   // 元の表面の部分
            public NativeList<FractureVertex> caps;      // 切り口の部分
            public NativeList<int> neighbors;            // 切り口を共有している隣のセル
            public NativeList<int2> capOwners;           // 切り口1枚ごとの (向こうのセル, 頂点数)
        }

        // 欠ける壊れ方の指定。衝突点から radius 以内に中心があるセルだけを外し、残りは塊としてまとめる
        public struct ChipRequest
        {
            public Vector3 impactPoint;
            public float radius;
        }

        NativeArray<FractureVertex> triangles;
        readonly List<Cell> cells = new List<Cell>();
        JobHandle handle;
        bool disposed;

        public bool IsCompleted => handle.IsCompleted;

        public void Schedule(FractureVertex[] worldVertices, int[] triangleIndices, List<Vector3> seeds, Bounds bounds,
            Vector3 grainAxis, float grainStretch)
        {
            // 元メッシュの全三角形。全セルのジョブで共通に読み取り専用で使う
            triangles = FractureMeshUtility.BuildTriangleArray(worldVertices, triangleIndices, Allocator.Persistent);

            var handles = new NativeArray<JobHandle>(seeds.Count, Allocator.Temp);
            var planeList = new List<float4>();
            var ownerList = new List<int>();

            for (int s = 0; s < seeds.Count; s++)
            {
                VoronoiFracture.BuildCellPlanes(seeds, s, bounds, grainAxis, grainStretch, planeList, ownerList);

                var cell = new Cell
                {
                    planes = new NativeArray<float4>(planeList.ToArray(), Allocator.Persistent),
                    planeOwners = new NativeArray<int>(ownerList.ToArray(), Allocator.Persistent),
                    surface = new NativeList<FractureVertex>(256, Allocator.Persistent),
                    caps = new NativeList<FractureVertex>(128, Allocator.Persistent),
                    neighbors = new NativeList<int>(8, Allocator.Persistent),
                    capOwners = new NativeList<int2>(16, Allocator.Persistent),
                };
                cells.Add(cell);

                handles[s] = new FractureCellJob
                {
                    triangles = triangles,
                    cellPlanes = cell.planes,
                    planeOwners = cell.planeOwners,
                    meshCenter = bounds.center,
                    meshExtent = bounds.size.magnitude + 1f,
                    outVertices = cell.surface,
                    outCapVertices = cell.caps,
                    outNeighbors = cell.neighbors,
                    outCapOwners = cell.capOwners,
                }.Schedule();
            }

            handle = JobHandle.CombineDependencies(handles);
            handles.Dispose();
            JobHandle.ScheduleBatchedJobs(); // すぐにワーカースレッドで走り始めさせる
        }

        // 計算の完了を待ってMeshを作る(Meshの作成はメインスレッドでしかできない)。小さすぎる破片は捨てる
        // 割合だけで判定すると、ホテルの壁のような大きい物の「小さい破片」が人より大きくなるので、絶対的な体積でも判定する
        // worldToSolid: 割れた瞬間のワールド座標 → 元の物体の座標(立体テクスチャ用。→ FractureMeshUtility.SolidUVChannel)
        public List<FracturePiece> Complete(float totalVolume, float minFragmentVolume, Matrix4x4 worldToSolid) =>
            Complete(totalVolume, minFragmentVolume, worldToSolid, null, out _);

        // chip を渡すと欠ける壊れ方になる: 衝突点から chip.radius 以内に中心があるセル(と衝突点のセル)だけを破片として返し、
        // 残りのセルは「切り口でつながっている塊」ごとに1つの FracturePart にまとめて parts に返す
        // 残るセルが無ければ(範囲が物体全体を覆った)、全部が破片になり parts は空
        public List<FracturePiece> Complete(float totalVolume, float minFragmentVolume, Matrix4x4 worldToSolid,
            ChipRequest? chip, out List<FracturePart> parts)
        {
            handle.Complete();
            parts = new List<FracturePart>();

            // 1. 使うセルを決める(元メッシュが無い・小さすぎるセルは捨てる)
            //    割合だけで判定すると、ホテルの壁のような大きい物の「小さい破片」が人より大きくなるので、絶対的な体積でも判定する
            var used = new List<int>();
            var centers = new Dictionary<int, Vector3>();
            var volumes = new Dictionary<int, float>();
            for (int i = 0; i < cells.Count; i++)
            {
                var cell = cells[i];
                if (cell.surface.Length + cell.caps.Length < 3) continue; // このセルに元メッシュが無かった(空洞部分など)
                MeasureCell(cell, out Vector3 center, out Vector3 size);
                float cellVolume = size.x * size.y * size.z;
                if (cellVolume < totalVolume * 0.0005f || cellVolume < minFragmentVolume) continue;
                used.Add(i);
                centers[i] = center;
                volumes[i] = cellVolume * 0.5f; // 外枠の箱の半分を体積の目安にする(凸の塊は箱の半分くらい)
            }

            // 2. 外れるセルと残るセルに分ける
            var detached = new HashSet<int>();
            if (chip.HasValue)
            {
                var c = chip.Value;
                int nearest = -1;
                float nearestDist = float.MaxValue;
                foreach (int i in used)
                {
                    float d = Vector3.Distance(centers[i], c.impactPoint);
                    if (d <= c.radius || i == 0) detached.Add(i); // セル0 は衝突点の種のセル。必ず外す
                    if (d < nearestDist) { nearestDist = d; nearest = i; }
                }
                if (detached.Count == 0 && nearest >= 0) detached.Add(nearest); // 少なくとも1つは欠ける
            }
            else
            {
                foreach (int i in used) detached.Add(i);
            }

            // 3. 外れるセルは今まで通り1個ずつ破片にする
            var pieces = new List<FracturePiece>();
            foreach (int i in used)
            {
                if (!detached.Contains(i)) continue;
                var cell = cells[i];
                Mesh mesh = FractureMeshUtility.BuildMesh(cell.surface, cell.caps, worldToSolid, out Vector3 center);
                pieces.Add(new FracturePiece(mesh, center, volumes[i])
                {
                    cell = i,
                    neighbors = cell.neighbors.AsArray().ToArray(),
                });
            }

            // 4. 残るセルを、切り口でつながっているもの同士でまとめる(幅優先でたどる)
            //    隣の情報は両側のジョブが別々に出すので、どちらか片方が「隣」と言えばつながっているとみなす
            var remaining = new HashSet<int>();
            foreach (int i in used) if (!detached.Contains(i)) remaining.Add(i);
            var adjacency = new Dictionary<int, List<int>>();
            foreach (int i in remaining) adjacency[i] = new List<int>();
            foreach (int i in remaining)
                foreach (int n in cells[i].neighbors)
                    if (remaining.Contains(n) && n != i) { adjacency[i].Add(n); adjacency[n].Add(i); }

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
                parts.Add(BuildPart(component, volumes, centers, worldToSolid));
            }

            Dispose();
            return pieces;
        }

        // セルの頂点の平均(BuildMesh の中心と同じ)と外枠の大きさ
        static void MeasureCell(Cell cell, out Vector3 center, out Vector3 size)
        {
            float3 sum = float3.zero, min = new float3(float.MaxValue), max = new float3(float.MinValue);
            int count = 0;
            void Add(NativeList<FractureVertex> list)
            {
                for (int i = 0; i < list.Length; i++)
                {
                    float3 p = list[i].position;
                    sum += p; min = math.min(min, p); max = math.max(max, p);
                    count++;
                }
            }
            Add(cell.surface);
            Add(cell.caps);
            center = count > 0 ? (Vector3)(sum / count) : Vector3.zero;
            size = count > 0 ? (Vector3)(max - min) : Vector3.zero;
        }

        // 残るセルの塊を1つの物にする
        //   見た目: 全セルの表面と切り口を1つのメッシュにまとめる。ただし塊の中のセル同士の切り口(外から見えない)は入れない
        //   当たり判定: 塊はへこんだ形になり得る(穴の開いた壁など)。動く物の MeshCollider は凸しか使えないので、
        //              セルごとの凸の当たり判定を複数持たせる(1つの Rigidbody に複数のコライダー = 複合コライダー)
        FracturePart BuildPart(List<int> component, Dictionary<int, float> volumes, Dictionary<int, Vector3> centers, Matrix4x4 worldToSolid)
        {
            var members = new HashSet<int>(component);
            var surface = new NativeList<FractureVertex>(1024, Allocator.Temp);
            var caps = new NativeList<FractureVertex>(512, Allocator.Temp);
            float volume = 0f;
            foreach (int i in component)
            {
                var cell = cells[i];
                volume += volumes[i];
                surface.AddRange(cell.surface.AsArray());
                int offset = 0;
                foreach (var owner in cell.capOwners)
                {
                    if (!members.Contains(owner.x)) // 向こうが外れたセル・箱の面なら外から見える切り口
                        caps.AddRange(cell.caps.AsArray().GetSubArray(offset, owner.y));
                    offset += owner.y;
                }
            }
            Mesh mesh = FractureMeshUtility.BuildMesh(surface, caps, worldToSolid, out Vector3 center);
            surface.Dispose();
            caps.Dispose();

            // セルごとの凸の当たり判定(塊の中心を原点にする)。一度セル単体のメッシュを作って縮め、使い終わったら捨てる
            var colliders = new Mesh[component.Count];
            for (int k = 0; k < component.Count; k++)
            {
                var cell = cells[component[k]];
                Mesh cellMesh = FractureMeshUtility.BuildMesh(cell.surface, cell.caps, worldToSolid, out Vector3 cellCenter);
                colliders[k] = FractureMeshUtility.BuildInsetColliderMesh(cellMesh, cellCenter - center);
                Object.Destroy(cellMesh);
            }

            return new FracturePart { mesh = mesh, center = center, volume = volume, colliders = colliders };
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;

            handle.Complete(); // ジョブが使っている最中のメモリは解放できないので、先に完了を待つ
            if (triangles.IsCreated) triangles.Dispose();
            foreach (var cell in cells)
            {
                cell.planes.Dispose();
                cell.planeOwners.Dispose();
                cell.surface.Dispose();
                cell.caps.Dispose();
                cell.neighbors.Dispose();
                cell.capOwners.Dispose();
            }
            cells.Clear();
        }
    }
}
