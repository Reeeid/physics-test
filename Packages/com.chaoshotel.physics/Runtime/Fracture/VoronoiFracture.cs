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
    internal static class VoronoiFracture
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
    internal sealed class VoronoiFractureTask : System.IDisposable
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

        // 切らずにそのまま使う凸の塊(欠ける時、当たった所から遠いもの)
        //   欠ける時に大きな塊を毎回まるごと切り直すと、遠くの凸の塊まで外側の大きなセルの境目で細かく切られ、
        //   組み立てでまたくっつけ直す(大きな物ほど遅い)。遠い塊はどうせ残る塊の一部なので、切らずにそのまま通す
        //   そのまま通した塊は、どの種のセルにも入れず「残り」という仮のセル(番号 = cellCount)に入れる
        bool[] passThrough;                       // ソースごと: そのまま通すか
        readonly List<int> passSources = new List<int>();
        Vector3[] squashedSeeds;                  // 点がどのセルにあるかを調べる用(木目方向に縮めた空間での種)
        Vector3 grainAxis;
        float grainSquash = 1f;

        public bool IsCompleted => handle.IsCompleted;

        // 元の物体用: メッシュ全体を1つのソースにする(face は全部「元の表面」)
        public void Schedule(FractureVertex[] worldVertices, int[] triangleIndices, List<Vector3> seeds, Bounds bounds,
            Vector3 grainAxis, float grainStretch)
        {
            var whole = FractureMeshUtility.BuildTriangleArray(worldVertices, triangleIndices, Allocator.Persistent);
            Schedule(new List<NativeArray<FractureVertex>> { whole }, seeds, bounds, grainAxis, grainStretch);
        }

        // 凸の塊の集まり用: 各ソースは閉じた凸の立体の三角形(ワールド座標、3頂点で1つ)。所有権はこのタスクに移る
        //   sliceRadius > 0 なら、外接球が「sliceCenter から sliceRadius の球」に掛からない凸の塊は切らずにそのまま通す(欠ける時用)
        public void Schedule(List<NativeArray<FractureVertex>> sourceTriangles, List<Vector3> seeds, Bounds bounds,
            Vector3 grainAxis, float grainStretch, Vector3 sliceCenter = default, float sliceRadius = 0f)
        {
            sources.AddRange(sourceTriangles);
            cellCount = seeds.Count;

            // 点 → セルを調べる用。セルは木目方向に縮めた空間での「一番近い種」の領域(BuildCellPlanes と同じ)
            this.grainAxis = grainAxis.normalized;
            grainSquash = 1f / Mathf.Max(1f, grainStretch);
            squashedSeeds = new Vector3[seeds.Count];
            for (int i = 0; i < seeds.Count; i++) squashedSeeds[i] = Squash(seeds[i]);

            // 凸の塊ごとの外接球。セルの平面のどれか1枚より完全に外にある塊は、そのセルと重ならないのでジョブを出さない
            // (凸の塊が多い大きな物を割ると、「セル × 凸の塊」の組のほとんどは重ならない。全部にジョブとメモリを用意すると、
            //  割り始めのフレームだけで 20ms かかっていた)
            var sphereCenter = new float3[sources.Count];
            var sphereRadius = new float[sources.Count];
            for (int s = 0; s < sources.Count; s++)
            {
                var tris = sources[s];
                float3 sum = float3.zero;
                for (int k = 0; k < tris.Length; k++) sum += tris[k].position;
                float3 center = tris.Length > 0 ? sum / tris.Length : float3.zero;
                float r2 = 0f;
                for (int k = 0; k < tris.Length; k++) r2 = math.max(r2, math.distancesq(tris[k].position, center));
                sphereCenter[s] = center;
                sphereRadius[s] = math.sqrt(r2) + 0.001f;
            }

            passThrough = new bool[sources.Count];
            if (sliceRadius > 0f && sources.Count > 1)
            {
                for (int s = 0; s < sources.Count; s++)
                {
                    if (math.distance(sphereCenter[s], (float3)sliceCenter) <= sliceRadius + sphereRadius[s]) continue;
                    passThrough[s] = true;
                    passSources.Add(s);
                }
            }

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
                    if (passThrough[s]) continue;
                    if (sources.Count > 1 && OutsideAnyPlane(planeList, sphereCenter[s], sphereRadius[s])) continue;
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

            handle = JobHandle.CombineDependencies(handles.GetSubArray(0, h));
            handles.Dispose();
            JobHandle.ScheduleBatchedJobs(); // すぐにワーカースレッドで走り始めさせる
        }

        // ---- 組み立て ----
        // 島に分け、破片・塊の形と頂点の配列を作る処理は重い(凸の塊の多い物を欠けさせると1回で数百ms)ので、専用のスレッドで行う
        //   1. BeginAssembly(メイン): ジョブの結果を普通の配列に写し、ネイティブメモリを解放する
        //      (NativeList は Unity の安全チェックの都合で、Job System 以外のスレッドからは触らない)
        //   2. Assemble(専用スレッド、FractureWorker): 島に分け、外れる島と残る塊を決め、全部の形と頂点の配列を作る。Unity のオブジェクトには触らない
        //   3. FinishAssembly(メイン): 配列から Mesh を作り、Pieces / Parts にする(Mesh を作れるのはメインスレッドだけ)
        // 専用スレッドで計算している間も、元の物体は普通に動き続ける(破片が出るのはその分だけ遅れる)

        // ジョブの結果1個分を普通の配列に写したもの
        sealed class SliceData
        {
            public int cell;
            public int source;
            public FractureVertex[] surface;
            public FractureVertex[] caps;
            public int2[] capOwners;
            public bool pristine;      // 切らずにそのまま通した凸の塊(前回の形のまま)
        }

        // 島: 1つのセルの中で、つながっている切れ端の集まり
        //   穴の開いた物を割ると、1つのセルが穴をまたいで「穴の左右の2つの部分」を含むことがある。これを1つの破片にすると、
        //   片方が宙に浮いたまま、もう片方と一緒に動く破片になる。つながっていない部分は別の島 = 別の破片にする
        sealed class Island
        {
            public int cell;
            public readonly List<int> slices = new List<int>();
            public float volume;
            public Vector3 center;
        }

        // 作る予定の物1個(破片 or 残る塊)
        struct BuildOrder
        {
            public List<int> slices;
            public bool isPart;
            public int cell;            // 破片の時のセル番号
            public HashSet<int> neighbors;
        }

        List<SliceData> data;             // ジョブの結果(BeginAssembly で写す)
        Dictionary<long, int> sliceAt;    // (セル, ソース) → data の番号(中身のある切れ端だけ)
        float assemblyTotalVolume;
        float assemblyMinVolume;
        Matrix4x4 assemblyWorldToSolid;
        ChipRequest? assemblyChip;
        readonly List<BuildOrder> orders = new List<BuildOrder>();
        // 専用スレッドで作った形(Mesh になる前の配列)。FinishAssembly で Mesh にする
        readonly List<(ConvexBodyBuilder.Body body, BuildOrder order)> built = new List<(ConvexBodyBuilder.Body, BuildOrder)>();

        public List<FracturePiece> Pieces { get; } = new List<FracturePiece>();
        public List<FracturePart> Parts { get; } = new List<FracturePart>();

        // 全部を一度に作る(時間を分けなくてよい時用)
        // 球がどれかの平面(内側は n・x <= d)より完全に外にあるか
        static bool OutsideAnyPlane(List<float4> planes, float3 center, float radius)
        {
            foreach (var p in planes)
                if (math.dot(p.xyz, center) - p.w > radius) return true;
            return false;
        }

        public List<FracturePiece> Complete(float totalVolume, float minFragmentVolume, Matrix4x4 worldToSolid) =>
            Complete(totalVolume, minFragmentVolume, worldToSolid, null, out _);

        public List<FracturePiece> Complete(float totalVolume, float minFragmentVolume, Matrix4x4 worldToSolid,
            ChipRequest? chip, out List<FracturePart> parts)
        {
            BeginAssembly(totalVolume, minFragmentVolume, worldToSolid, chip);
            Assemble();
            FinishAssembly();
            parts = Parts;
            return Pieces;
        }

        // 1. メインスレッド: ジョブの完了を待ち、結果を普通の配列に写してネイティブメモリを解放する
        public void BeginAssembly(float totalVolume, float minFragmentVolume, Matrix4x4 worldToSolid, ChipRequest? chip)
        {
            handle.Complete();
            assemblyTotalVolume = totalVolume;
            assemblyMinVolume = minFragmentVolume;
            assemblyWorldToSolid = worldToSolid;
            assemblyChip = chip;

            data = new List<SliceData>(slices.Count);
            foreach (var slice in slices)
            {
                data.Add(new SliceData
                {
                    cell = slice.cell,
                    source = slice.source,
                    surface = slice.surface.AsArray().ToArray(),
                    caps = slice.caps.AsArray().ToArray(),
                    capOwners = slice.capOwners.AsArray().ToArray(),
                });
            }
            foreach (int src in passSources)
            {
                data.Add(new SliceData
                {
                    cell = cellCount, // 仮のセル「残り」
                    source = src,
                    surface = sources[src].ToArray(),
                    caps = System.Array.Empty<FractureVertex>(),
                    capOwners = System.Array.Empty<int2>(),
                    pristine = true,
                });
            }
            Dispose(); // ネイティブメモリはもう要らない
        }

        // 2. 専用スレッド: 何を作るかを決めて、全部の形を作る(Unity のオブジェクトには触らない)
        //   chip を渡すと欠ける壊れ方: 衝突点から chip.radius 以内に中心がある島(と衝突点のセルの、衝突点に一番近い島)だけを破片にし、
        //   残りの島は「切り口でつながっているもの」ごとに1つの FracturePart にまとめる。残る島が無ければ全部が破片
        // 小さすぎる島は捨てる。割合だけで判定すると、ホテルの壁のような大きい物の「小さい破片」が人より大きくなるので、絶対的な体積でも判定する
        // worldToSolid: 割れた瞬間のワールド座標 → 元の物体の座標(立体テクスチャ用。→ FractureMeshUtility.SolidUVChannel)
        public void Assemble()
        {
            using var _ = AssembleMarker.Auto();
            float totalVolume = assemblyTotalVolume, minFragmentVolume = assemblyMinVolume;
            var chip = assemblyChip;
            var slices = data; // 以下は写した配列を読む(ネイティブの slices には触らない)
            int n = slices.Count;

            // 1. 中身のある切れ端の体積と重心
            sliceAt = new Dictionary<long, int>();
            var sliceVolume = new float[n];
            var sliceCenter = new Vector3[n];
            var measure = new List<FractureVertex>();
            for (int i = 0; i < n; i++)
            {
                var slice = slices[i];
                if (slice.surface.Length + slice.caps.Length < 3) continue; // このセルにこのソースが無かった
                measure.Clear();
                for (int k = 0; k < slice.surface.Length; k++) measure.Add(slice.surface[k]);
                for (int k = 0; k < slice.caps.Length; k++) measure.Add(slice.caps[k]);
                ConvexBodyBuilder.MeasureConvex(measure, out float v, out Vector3 centroid);
                if (v < 1e-7f) continue; // 潰れた切れ端
                sliceAt[Key(slice.cell, slice.source)] = i;
                sliceVolume[i] = v;
                sliceCenter[i] = centroid;
            }

            // 2. 島に分ける: 同じセルの切れ端同士は、元の凸の塊同士が接していた面(face ≥ 0)でつながっている
            var parent = new int[n];
            for (int i = 0; i < n; i++) parent[i] = i;
            int Find(int x) { while (parent[x] != x) { parent[x] = parent[parent[x]]; x = parent[x]; } return x; }
            foreach (int i in sliceAt.Values)
            {
                var slice = slices[i];
                for (int t = 0; t + 2 < slice.surface.Length; t += 3)
                {
                    int face = slice.surface[t].face;
                    if (face >= 0 && sliceAt.TryGetValue(Key(slice.cell, face), out int j))
                    {
                        int a = Find(i), b = Find(j);
                        if (a != b) parent[b] = a;
                    }
                }
            }

            var islands = new List<Island>();
            var islandOf = new int[n];
            var islandIndexOfRoot = new Dictionary<int, int>();
            foreach (int i in sliceAt.Values)
            {
                int root = Find(i);
                if (!islandIndexOfRoot.TryGetValue(root, out int index))
                {
                    index = islands.Count;
                    islandIndexOfRoot[root] = index;
                    islands.Add(new Island { cell = slices[i].cell });
                }
                var island = islands[index];
                island.slices.Add(i);
                island.center = (island.center * island.volume + sliceCenter[i] * sliceVolume[i]) / (island.volume + sliceVolume[i]);
                island.volume += sliceVolume[i];
                islandOf[i] = index;
            }

            // 「残り」(そのまま通した塊)と、切った塊の切れ端との境目のつながり。セルをまたぐので島には入れず、島同士の隣として扱う
            //   切った塊の側: 向こう側がそのまま通した塊なら、「残り」のセルの切れ端
            //   そのまま通した塊の側: 向こう側が切った塊なら、境目の三角形の重心が入っているセルの切れ端(TargetCell)
            // 「残り」の島と、それに接する島は外さない(遠くの大きな部分なので、どのみち残る塊になる)。小さくても捨てない
            var extra = new List<int>[n];
            var forced = new bool[islands.Count];
            foreach (int i in sliceAt.Values)
            {
                var slice = slices[i];
                if (slice.pristine) forced[islandOf[i]] = true;
                for (int t = 0; t + 2 < slice.surface.Length; t += 3)
                {
                    int face = slice.surface[t].face;
                    if (face < 0 || passThrough == null || face >= passThrough.Length) continue;
                    if (slice.pristine == passThrough[face]) continue; // 同じ側同士は島の中のつながり(上で済み)
                    int cell = TargetCell(slice.cell, face, Centroid(slice.surface, t));
                    if (!sliceAt.TryGetValue(Key(cell, face), out int j)) continue;
                    (extra[i] ??= new List<int>()).Add(j);
                    (extra[j] ??= new List<int>()).Add(i);
                    forced[islandOf[i]] = forced[islandOf[j]] = true;
                }
            }

            // 小さすぎる島は捨てる。捨てた島との境目は「見える切り口」になる(sliceAt から消すと、向こう側が無い扱いになる)
            var used = new List<int>();
            for (int k = 0; k < islands.Count; k++)
            {
                var island = islands[k];
                if (forced[k]) { used.Add(k); continue; }
                if (island.volume < totalVolume * 0.0005f || island.volume < minFragmentVolume)
                {
                    foreach (int i in island.slices) sliceAt.Remove(Key(slices[i].cell, slices[i].source));
                    continue;
                }
                used.Add(k);
            }

            var isUsed = new bool[islands.Count];
            foreach (int k in used) isUsed[k] = true;

            // 3. 外れる島と残る島に分ける
            var detached = new bool[islands.Count];
            if (chip.HasValue)
            {
                var request = chip.Value;
                int nearest = -1, nearestOfSeed = -1;
                float nearestDist = float.MaxValue, nearestSeedDist = float.MaxValue;
                foreach (int k in used)
                {
                    if (forced[k]) continue;
                    float d = Vector3.Distance(islands[k].center, request.impactPoint);
                    if (d <= request.radius) detached[k] = true;
                    if (d < nearestDist) { nearestDist = d; nearest = k; }
                    if (islands[k].cell == 0 && d < nearestSeedDist) { nearestSeedDist = d; nearestOfSeed = k; } // セル0 は衝突点の種のセル
                }
                if (nearestOfSeed >= 0) detached[nearestOfSeed] = true; // 衝突点の島は必ず外す
                else if (nearest >= 0) detached[nearest] = true;        // 少なくとも1つは欠ける
            }
            else
            {
                foreach (int k in used) detached[k] = true;
            }

            // 隣のセル(切り口の向こう側)。破片の neighbors と、残る島のつながりに使う
            // 切り口の向こう側の切れ端は同じ凸の塊(ソース)から切り出したものなので、凸の中で必ずつながっている
            HashSet<int> NeighborIslands(Island island)
            {
                var result = new HashSet<int>();
                foreach (int i in island.slices)
                {
                    var slice = slices[i];
                    foreach (var owner in slice.capOwners)
                        if (owner.x >= 0 && sliceAt.TryGetValue(Key(owner.x, slice.source), out int j)) result.Add(islandOf[j]);
                    if (extra[i] != null)
                        foreach (int j in extra[i])
                            result.Add(islandOf[j]); // つながりのある島は外さず捨てないので、必ず使われている
                }
                return result;
            }

            // 4. 外れる島は1個ずつ破片にする
            foreach (int k in used)
            {
                if (!detached[k]) continue;
                var cells = new HashSet<int>();
                foreach (int other in NeighborIslands(islands[k]))
                    if (islands[other].cell != islands[k].cell && islands[other].cell < cellCount) cells.Add(islands[other].cell);
                orders.Add(new BuildOrder { slices = islands[k].slices, isPart = false, cell = islands[k].cell, neighbors = cells });
            }

            // 5. 残る島を、切り口でつながっているもの同士でまとめる(幅優先でたどる)
            var visited = new bool[islands.Count];
            var queue = new Queue<int>();
            foreach (int start in used)
            {
                if (detached[start] || visited[start]) continue;
                visited[start] = true;
                var members = new List<int>();
                queue.Enqueue(start);
                while (queue.Count > 0)
                {
                    int u = queue.Dequeue();
                    members.AddRange(islands[u].slices);
                    foreach (int v in NeighborIslands(islands[u]))
                    {
                        if (detached[v] || visited[v] || !isUsed[v]) continue;
                        visited[v] = true;
                        queue.Enqueue(v);
                    }
                }
                orders.Add(new BuildOrder { slices = members, isPart = true, cell = -1 });
            }

            // 全部の形を作る
            foreach (var order in orders)
            {
                if (order.isPart)
                    built.Add((BuildBody(order.slices, true)[0], order));
                else
                    foreach (var body in BuildBody(order.slices, false)) // 見えている面が離れた部分に分かれていれば、部分ごとに別の破片
                        built.Add((body, order));
            }
        }

        // 3. メインスレッド: 配列から Mesh を作る
        public void FinishAssembly()
        {
            foreach (var (body, order) in built)
            {
                var mesh = FractureMeshUtility.CreateMesh(body.mesh);
                Mesh[] colliders = null;
                if (body.colliders != null)
                {
                    colliders = new Mesh[body.colliders.Length];
                    for (int i = 0; i < colliders.Length; i++) colliders[i] = FractureMeshUtility.CreateColliderMesh(body.colliders[i]);
                }

                if (order.isPart)
                {
                    Parts.Add(new FracturePart
                    {
                        mesh = mesh,
                        center = body.center,
                        volume = body.volume,
                        colliders = colliders,
                        convexCells = body.cells,
                    });
                }
                else
                {
                    Pieces.Add(new FracturePiece(mesh, body.center, body.volume)
                    {
                        cell = order.cell,
                        neighbors = new List<int>(order.neighbors).ToArray(),
                        convexCells = body.cells,
                        colliders = colliders, // 破片は null(見た目のメッシュから凸の当たり判定を1つ作る)
                    });
                }
            }
            built.Clear();
        }

        static long Key(int cell, int source) => ((long)cell << 32) | (uint)source;

        // 境目の面の向こう側(ソース face)の切れ端が、どのセルにあるか
        //   ・向こうがそのまま通した塊 → 「残り」のセル
        //   ・こちらが切った塊 → 同じセル(同じセルの平面で切ったので、境目の向こうも同じセルに入っている)
        //   ・こちらがそのまま通した塊で、向こうが切った塊 → 境目の三角形の重心が入っているセル
        //     (こちらの三角形は前回の形のままなので、向こうの切れ端の境目と1対1には対応しない。重心で一番近いものを選ぶ)
        int TargetCell(int fromCell, int face, Vector3 point)
        {
            if (passThrough != null && face < passThrough.Length && passThrough[face]) return cellCount;
            if (fromCell != cellCount) return fromCell;
            return CellOf(point);
        }

        // 点が入っているセル(木目方向に縮めた空間で一番近い種)
        int CellOf(Vector3 point)
        {
            Vector3 p = Squash(point);
            int best = 0;
            float bestD = float.MaxValue;
            for (int i = 0; i < squashedSeeds.Length; i++)
            {
                float d = (squashedSeeds[i] - p).sqrMagnitude;
                if (d < bestD) { bestD = d; best = i; }
            }
            return best;
        }

        Vector3 Squash(Vector3 x) => x + (grainSquash - 1f) * Vector3.Dot(grainAxis, x) * grainAxis;

        static Vector3 Centroid(FractureVertex[] tris, int t) =>
            ((Vector3)tris[t].position + (Vector3)tris[t + 1].position + (Vector3)tris[t + 2].position) / 3f;

        static readonly ProfilerMarker AssembleMarker = new ProfilerMarker("Chaos.Voronoi.Assemble");
        static readonly ProfilerMarker BuildBodyMarker = new ProfilerMarker("Chaos.Voronoi.BuildBody");

        // 切れ端の集まりを1つの物にする。各三角形の「向こう側」を、この物の中の切れ端の番号に読み替えてから ConvexBodyBuilder に渡す
        //   ソースの面(face の印):  -1 / -2 はそのまま。0以上 = 前回の別の凸の塊 s' との境目
        //                           → 同じセルの (セル, s') の切れ端がこの物の中にあれば境目(見えない)、無ければ見える切り口
        //   新しい切り口(向こうのセル c'): 同じソースの (c', ソース) の切れ端がこの物の中にあれば境目、無ければ見える切り口
        // keepConvexCells: 残る塊は凸の塊の集まりのまま覚える(穴を正しく残す)。外れた破片は見えている面だけの1つの形にする(軽さ優先)
        List<ConvexBodyBuilder.Body> BuildBody(List<int> members, bool keepConvexCells)
        {
            using var _ = BuildBodyMarker.Auto();
            var local = new Dictionary<int, int>(); // slices の番号 → この物の中の番号
            foreach (int i in members) local[i] = local.Count;

            int Resolve(int cell, int source)
            {
                if (sliceAt.TryGetValue(Key(cell, source), out int i) && local.TryGetValue(i, out int li)) return li;
                return FractureVertex.CutFace;
            }

            var input = new List<ConvexBodyBuilder.Slice>(members.Count);
            foreach (int i in members)
            {
                var slice = data[i];
                var built = new ConvexBodyBuilder.Slice { pristine = slice.pristine };
                for (int t = 0; t + 2 < slice.surface.Length; t += 3)
                {
                    int face = slice.surface[t].face;
                    int target = face < 0 ? face : Resolve(TargetCell(slice.cell, face, Centroid(slice.surface, t)), face);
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
            return keepConvexCells
                ? new List<ConvexBodyBuilder.Body> { ConvexBodyBuilder.Build(input, assemblyWorldToSolid) }
                : ConvexBodyBuilder.BuildPieces(input, assemblyWorldToSolid);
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
