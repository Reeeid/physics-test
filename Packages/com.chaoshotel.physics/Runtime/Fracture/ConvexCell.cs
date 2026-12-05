using System.Collections.Generic;
using Unity.Mathematics;
using Unity.Profiling;
using UnityEngine;

namespace ChaosHotel.Physics.Fracture
{
    // 凸の塊1個。破片・欠けて残った塊は、どれも「凸の塊の集まり」として形を覚えておく
    //
    // なぜ凸の集まりにするか: ボロノイの切り出し(FractureCellJob)は、切る前の形が凸であることを前提にしている
    //   ・切り口は、切断面と形の交点を1枚の凸多角形として張るので、穴の開いた形を切ると穴の上まで切り口でふさがる
    //   ・破片の当たり判定は凸の MeshCollider なので、穴をまたぐ破片は穴の上まで見えない当たり判定で埋まる
    // 凸の塊を1個ずつ切れば、どちらの前提も崩れない。凸の塊を凸の平面で切った結果も凸なので、何度欠けても同じやり方で続けられる
    //
    // triangles: 3頂点で1つの三角形。座標は持ち主の物体のローカル(破片の中心が原点、軸は割れた瞬間のワールド軸)
    // 各頂点の face(FractureVertex.face): -1 = 元の表面、-2 = 見えている切り口、0以上 = 同じ物体の何番目の凸の塊との境目
    internal sealed class ConvexCell
    {
        public FractureVertex[] triangles;
        public float volume;
    }

    // 凸の塊の集まりから、1つの物(破片・残った塊)に必要なものをまとめて作る
    // 専用のスレッド(FractureWorker)で動くので、Unity のオブジェクト(Mesh など)には触らない。Mesh は配列まで作って返す
    internal static class ConvexBodyBuilder
    {
        // 統合しても凸のままか、の判定の許容誤差(平面から外へこの距離までははみ出してよい)
        const float ConvexEpsilon = 0.002f;

        // 凸の切れ端1個(ジョブの結果1つ分)。triangles は割れた瞬間のワールド座標
        // targets は三角形ごとの「向こう側」: -1 = 元の表面、-2 = 見えている切り口、0以上 = 同じ物の中の何番目の切れ端との境目
        internal sealed class Slice
        {
            public readonly List<FractureVertex> triangles = new List<FractureVertex>();
            public readonly List<int> targets = new List<int>(); // triangles.Count / 3 個
            // 切らずにそのまま通した凸の塊(前回まとめ直して面も張り直した形のまま)。そのまま通した塊同士の統合と、面の張り直しを省く
            public bool pristine;

            public void Add(FractureVertex a, FractureVertex b, FractureVertex c, int target)
            {
                triangles.Add(a); triangles.Add(b); triangles.Add(c);
                targets.Add(target);
            }
        }

        internal struct Body
        {
            public FractureMeshUtility.MeshArrays mesh; // 表面(サブメッシュ0)+ 見えている切り口(サブメッシュ1)。中心が原点。Mesh にするのはメインスレッド
            public Vector3 center;       // 割れた瞬間のワールド座標
            public float volume;
            public ConvexCell[] cells;   // 次に割る時のための凸の塊(中心が原点)
            public Vector3[][] colliders; // 凸の塊ごとの当たり判定の頂点(3頂点で1三角形。中心基準、2mm 内側に縮めてある)。外れた破片は null
        }

        // 統合中の凸の塊
        sealed class Group
        {
            public List<FractureVertex> triangles = new List<FractureVertex>();
            public List<int> targets = new List<int>(); // 切れ端の番号のまま持つ(どのグループかは groupOf で引く)
            public float volume;
            public Vector3 centroid;
            public bool alive = true;
            public bool pristine;        // 前回の形のまま(→ Slice.pristine)。統合したら外す
            public int version;          // 中身が変わるたびに増やす(「統合できなかった組」の覚え書きを無効にするため)

            // 統合の判定に使う形(面の平面と頂点)。中身が変わったら作り直す
            public List<FacePlane> planes;
            public List<Vector3> points;
        }

        // 凸の塊の面1枚(同じ平面に乗っている三角形をまとめたもの)
        // 切り出しを繰り返すと、1枚の面が細い三角形にたくさん割れる。細い三角形1枚から向きを計算すると誤差が大きく、
        // 遠くの頂点が「平面の外にはみ出している」と誤判定されて統合できなくなる(凸の塊が増え続け、判定も重くなる)。
        // 面積で重み付けして平均した平面を使えば、細い三角形の誤差はほぼ消える
        sealed class FacePlane
        {
            public Vector3 normalSum;    // 面積 × 法線 の合計
            public float dSum;           // 面積 × 原点からの距離 の合計
            public float area;
            public Vector3 normal;
            public float d;
            public readonly List<int> targets = new List<int>(); // この面の三角形の向こう側(重複なし。-1 / -2 / 切れ端の番号)
        }

        // 切れ端をまとめて1つの物にする
        //   1. くっつけても凸のままの隣同士を1つの凸の塊に統合する(当たり判定の数を減らす)
        //      穴から遠い所は元の形と同じく凸なので、ほとんどが1つに戻る。穴の周りだけが分かれたまま残る
        //   2. 凸の塊同士の境目の面は外から見えないので、見た目のメッシュには入れない
        static readonly ProfilerMarker MergeMarker = new ProfilerMarker("Chaos.Convex.Merge");
        static readonly ProfilerMarker OutputMarker = new ProfilerMarker("Chaos.Convex.Output");

        public static Body Build(List<Slice> slices, Matrix4x4 worldToSolid)
        {
            int n = slices.Count;
            var groups = new List<Group>(n);
            var groupOf = new int[n];
            for (int i = 0; i < n; i++)
            {
                var g = new Group();
                g.triangles.AddRange(slices[i].triangles);
                g.targets.AddRange(slices[i].targets);
                g.pristine = slices[i].pristine;
                MeasureConvex(g.triangles, out g.volume, out g.centroid);
                groups.Add(g);
                groupOf[i] = i;
            }

            // 1. 統合: 隣り合う(境目の面を持つ)2つが、くっつけても凸なら1つにする。統合できなくなるまで繰り返す
            //    判定は「隣のグループ1つにつき1回」。統合できなかった組は、どちらかの中身が変わるまで判定し直さない
            //    (以前は境目の三角形1枚ごとに同じ組を何度も判定していて、凸の塊が多い物で数秒かかった)
            var mergeScope = MergeMarker.Auto();
            bool mergedAny = true;
            var failed = new Dictionary<long, (int, int)>(); // (小さい番号, 大きい番号) → 失敗した時の両者の version
            var neighbors = new List<int>();
            while (mergedAny)
            {
                mergedAny = false;
                for (int a = 0; a < groups.Count; a++)
                {
                    var ga = groups[a];
                    if (!ga.alive) continue;

                    bool mergedHere = true;
                    while (mergedHere) // a が大きくなったら、新しくできた隣も含めて見直す
                    {
                        mergedHere = false;
                        CollectNeighbors(ga, a, groups, groupOf, neighbors);
                        foreach (int b in neighbors)
                        {
                            var gb = groups[b];
                            // 前回の形のまま同士は、前回の組み立てで統合できなかった組なので判定しない(大きな物の大半はこれ)
                            if (ga.pristine && gb.pristine) continue;
                            long key = a < b ? ((long)a << 32) | (uint)b : ((long)b << 32) | (uint)a;
                            var versions = a < b ? (ga.version, gb.version) : (gb.version, ga.version);
                            if (failed.TryGetValue(key, out var seen) && seen == versions) continue;

                            if (!CanMerge(ga, a, gb, b, groupOf))
                            {
                                failed[key] = versions;
                                continue;
                            }
                            Merge(ga, a, gb, b, groupOf);
                            mergedAny = mergedHere = true;
                            break;
                        }
                    }
                }
            }

            mergeScope.Dispose();
            using var outputScope = OutputMarker.Auto();

            // 2. 残ったグループに番号を振り直す
            var finalIndex = new int[groups.Count];
            int count = 0;
            float volume = 0f;
            Vector3 weighted = Vector3.zero;
            for (int g = 0; g < groups.Count; g++)
            {
                if (!groups[g].alive) { finalIndex[g] = -1; continue; }
                finalIndex[g] = count++;
                volume += groups[g].volume;
                weighted += groups[g].centroid * groups[g].volume;
            }
            Vector3 center = volume > 0f ? weighted / volume : Vector3.zero;

            // 3. 凸の塊(次に割る時用)と見た目の三角形を作る
            var cells = new ConvexCell[count];
            var colliders = new Vector3[count][];
            var surface = new List<FractureVertex>();
            var cuts = new List<FractureVertex>();
            for (int g = 0; g < groups.Count; g++)
            {
                if (finalIndex[g] < 0) continue;
                var group = groups[g];
                if (!group.pristine) SimplifyFaces(group, target => target < 0 ? target : finalIndex[groupOf[target]]); // 前回の形のままなら張り直し済み
                var local = new FractureVertex[group.triangles.Count];
                for (int t = 0; t < group.targets.Count; t++)
                {
                    int target = group.targets[t];
                    int face = target < 0 ? target : finalIndex[groupOf[target]];
                    for (int k = 0; k < 3; k++)
                    {
                        var v = group.triangles[t * 3 + k];
                        v.face = face;
                        if (face == FractureVertex.SurfaceFace) surface.Add(v);
                        else if (face == FractureVertex.CutFace) cuts.Add(v);
                        // 0以上 = 別の凸の塊との境目。外から見えないので描かない
                        v.position -= (float3)center;
                        local[t * 3 + k] = v;
                    }
                }
                cells[finalIndex[g]] = new ConvexCell { triangles = local, volume = group.volume };
                colliders[finalIndex[g]] = BuildCollider(local);
            }

            return new Body
            {
                mesh = FractureMeshUtility.BuildMeshArrays(surface, cuts, center, worldToSolid),
                center = center,
                volume = volume,
                cells = cells,
                colliders = colliders,
            };
        }

        static readonly ProfilerMarker SimplifyMarker = new ProfilerMarker("Chaos.Convex.Simplify");

        // 面の三角形を張り直して減らす
        //   切り出しを繰り返すと、1枚の平らな面が細い三角形にどんどん割れていく(切るたびに、面をまたぐ平面で三角形が分かれ、
        //   元に戻らない)。世代を重ねるほど頂点が増え、組み立て・当たり判定・描画が重くなる
        //   凸の塊の面は凸多角形なので、平面ごとに「外周の点の凸包」で扇形に張り直せば同じ形のまま三角形が減る
        // 張り直すのは、1つの平面に乗っている三角形がすべて同じ向こう側(切り口 −2 / 同じ凸の塊との境目)の時だけ
        //   ・元の表面(−1)は UV が三角形ごとに違う写し方なので、まとめると模様が崩れる。触らない
        //   ・向こう側が混ざった平面(一部が切り口・一部が境目)は、それぞれの部分が凸とは限らないので触らない
        // 新しい三角形の頂点は元の頂点をそのまま使う(位置・UV・縁からの近さを引き継ぐ。面の内側にあった点は消える)
        static void SimplifyFaces(Group group, System.Func<int, int> faceOf)
        {
            using var _ = SimplifyMarker.Auto();
            int triCount = group.targets.Count;
            if (triCount < 8) return;

            // 三角形を平面ごとにまとめる(向きは重心から外向き)
            var planeNormals = new List<Vector3>();
            var planeDs = new List<float>();
            var planeOf = new int[triCount];
            for (int t = 0; t < triCount; t++)
            {
                Vector3 a = group.triangles[t * 3].position, b = group.triangles[t * 3 + 1].position, c = group.triangles[t * 3 + 2].position;
                Vector3 cross = Vector3.Cross(b - a, c - a);
                float len = cross.magnitude;
                if (len < 1e-9f) { planeOf[t] = -1; continue; } // 潰れた三角形はどの平面にも入れない(張り直す面にあれば消える)
                Vector3 normal = cross / len;
                if (Vector3.Dot(normal, (a + b + c) / 3f - group.centroid) < 0f) normal = -normal;
                float d = Vector3.Dot(normal, a);
                int found = -1;
                for (int k = 0; k < planeNormals.Count; k++)
                    if (Vector3.Dot(planeNormals[k], normal) > 0.9995f && Mathf.Abs(planeDs[k] - d) < 0.0005f) { found = k; break; }
                if (found < 0) { found = planeNormals.Count; planeNormals.Add(normal); planeDs.Add(d); }
                planeOf[t] = found;
            }

            // 平面ごとに、向こう側が1種類か・何枚あるかを数える
            int planes = planeNormals.Count;
            var faceOfPlane = new int[planes];
            var mixed = new bool[planes];
            var count = new int[planes];
            var rawTarget = new int[planes];
            for (int k = 0; k < planes; k++) faceOfPlane[k] = int.MinValue;
            for (int t = 0; t < triCount; t++)
            {
                int k = planeOf[t];
                if (k < 0) continue;
                int face = faceOf(group.targets[t]);
                if (faceOfPlane[k] == int.MinValue) { faceOfPlane[k] = face; rawTarget[k] = group.targets[t]; }
                else if (faceOfPlane[k] != face) mixed[k] = true;
                count[k]++;
            }
            var simplify = new bool[planes];
            bool any = false;
            for (int k = 0; k < planes; k++)
            {
                simplify[k] = !mixed[k] && count[k] > 2 && faceOfPlane[k] != FractureVertex.SurfaceFace;
                any |= simplify[k];
            }
            if (!any) return;

            // 張り直さない三角形はそのまま残し、張り直す平面は外周の凸包から扇形を作る
            var newTris = new List<FractureVertex>(group.triangles.Count);
            var newTargets = new List<int>(triCount);
            var points = new List<FractureVertex>[planes];
            for (int t = 0; t < triCount; t++)
            {
                int k = planeOf[t];
                if (k >= 0 && simplify[k])
                {
                    (points[k] ??= new List<FractureVertex>()).Add(group.triangles[t * 3]);
                    points[k].Add(group.triangles[t * 3 + 1]);
                    points[k].Add(group.triangles[t * 3 + 2]);
                    continue;
                }
                if (k < 0 && IsPlaneSimplified(group, t, planeNormals, planeDs, simplify)) continue; // 張り直す面の上の潰れた三角形
                newTris.Add(group.triangles[t * 3]); newTris.Add(group.triangles[t * 3 + 1]); newTris.Add(group.triangles[t * 3 + 2]);
                newTargets.Add(group.targets[t]);
            }
            for (int k = 0; k < planes; k++)
            {
                if (!simplify[k]) continue;
                var hull = ConvexHull2D(points[k], planeNormals[k]);
                if (hull.Count < 3 || !SameArea(points[k], hull))
                {
                    // 凸包が作れなかった(点が一直線など)、または面が凸ではなかった: 元の三角形に戻す
                    //   凸とみなして統合する時は 2mm まではみ出しを許すので、薄い切れ端を取り込むと、平面の上の面が
                    //   L 字などのへこんだ形になることがある。凸包で張ると元より広い面になり、立体が閉じなくなる
                    //   (体積が増え、次に切った時に切り口がおかしくなる)ので、面積が変わる時は張り直さない
                    for (int i = 0; i + 2 < points[k].Count; i += 3)
                    {
                        newTris.Add(points[k][i]); newTris.Add(points[k][i + 1]); newTris.Add(points[k][i + 2]);
                        newTargets.Add(rawTarget[k]);
                    }
                    continue;
                }
                for (int i = 1; i + 1 < hull.Count; i++)
                {
                    newTris.Add(hull[0]); newTris.Add(hull[i]); newTris.Add(hull[i + 1]);
                    newTargets.Add(rawTarget[k]);
                }
            }

            group.triangles = newTris;
            group.targets = newTargets;
            group.planes = null; // 判定用の形も作り直す
            group.points = null;
        }

        // 三角形(3頂点ずつ)の面積の合計と、凸包の扇形の面積が同じか(0.5% まで)。違えば、面が凸ではないか隙間がある
        static bool SameArea(List<FractureVertex> triangles, List<FractureVertex> hull)
        {
            float before = 0f, after = 0f;
            for (int i = 0; i + 2 < triangles.Count; i += 3)
                before += Vector3.Cross((Vector3)triangles[i + 1].position - (Vector3)triangles[i].position,
                    (Vector3)triangles[i + 2].position - (Vector3)triangles[i].position).magnitude;
            for (int i = 1; i + 1 < hull.Count; i++)
                after += Vector3.Cross((Vector3)hull[i].position - (Vector3)hull[0].position,
                    (Vector3)hull[i + 1].position - (Vector3)hull[0].position).magnitude;
            return Mathf.Abs(after - before) <= before * 0.005f + 1e-7f;
        }

        // 潰れた三角形が、張り直す平面の上にあるか(あれば消してよい。張り直した面に含まれる)
        static bool IsPlaneSimplified(Group group, int t, List<Vector3> normals, List<float> ds, bool[] simplify)
        {
            for (int k = 0; k < normals.Count; k++)
            {
                if (!simplify[k]) continue;
                bool onPlane = true;
                for (int i = 0; i < 3 && onPlane; i++)
                    onPlane = Mathf.Abs(Vector3.Dot(normals[k], group.triangles[t * 3 + i].position) - ds[k]) < 0.0005f;
                if (onPlane) return true;
            }
            return false;
        }

        // 平面上の点の凸包(外周の点を、法線から見て反時計回りに並べる)。同じ位置の点(0.1mm 以内)は1つにまとめる
        static List<FractureVertex> ConvexHull2D(List<FractureVertex> input, Vector3 normal)
        {
            // 平面の中の2軸
            Vector3 u = Vector3.Cross(normal, Mathf.Abs(normal.x) < 0.9f ? Vector3.right : Vector3.up).normalized;
            Vector3 v = Vector3.Cross(normal, u);

            var unique = new List<FractureVertex>();
            var seen = new HashSet<Vector3Int>();
            foreach (var p in input)
                if (seen.Add(Vector3Int.RoundToInt((Vector3)p.position * 10000f))) unique.Add(p);
            if (unique.Count < 3) return unique;

            unique.Sort((a, b) =>
            {
                float ax = Vector3.Dot(a.position, u), bx = Vector3.Dot(b.position, u);
                if (ax != bx) return ax.CompareTo(bx);
                return Vector3.Dot(a.position, v).CompareTo(Vector3.Dot(b.position, v));
            });

            float Cross(FractureVertex o, FractureVertex a, FractureVertex b)
            {
                Vector3 oa = (Vector3)a.position - (Vector3)o.position, ob = (Vector3)b.position - (Vector3)o.position;
                return Vector3.Dot(oa, u) * Vector3.Dot(ob, v) - Vector3.Dot(oa, v) * Vector3.Dot(ob, u);
            }

            // Andrew の単調連鎖法(一直線に並ぶ点は外す)
            var hull = new List<FractureVertex>(unique.Count * 2);
            foreach (var p in unique)
            {
                while (hull.Count >= 2 && Cross(hull[hull.Count - 2], hull[hull.Count - 1], p) <= 1e-10f) hull.RemoveAt(hull.Count - 1);
                hull.Add(p);
            }
            int lower = hull.Count + 1;
            for (int i = unique.Count - 2; i >= 0; i--)
            {
                var p = unique[i];
                while (hull.Count >= lower && Cross(hull[hull.Count - 2], hull[hull.Count - 1], p) <= 1e-10f) hull.RemoveAt(hull.Count - 1);
                hull.Add(p);
            }
            hull.RemoveAt(hull.Count - 1);
            return hull;
        }

        // 外れた破片用: 凸の塊にまとめ直さず、見えている面(表面・見える切り口)だけを形として返す。当たり判定は作らない(null)
        //   凸の塊を何個も持たせると、次に割る時のジョブ数・当たり判定の数・三角形の数が世代ごとに膨らむ(→ docs/physics/02 §5)
        //   代わりに、破片自身にへこみや穴があると、次に割った時の切り口と、凸の当たり判定では埋まる(小さい破片なので目立たない)
        // 見えている面が離れた部分に分かれていたら、部分ごとに別の破片にする
        //   へこんだ形をセルで切ると、1つの切れ端の中で部分が離れることがある。1つの破片のままだと、片方が宙に浮いて一緒に動く
        // slices の境目(向こう側が0以上)は、全部この破片の中の面なので描かない
        public static List<Body> BuildPieces(List<Slice> slices, Matrix4x4 worldToSolid)
        {
            // 見えている三角形を集める(切れ端ごとに面を張り直してから)
            var visible = new List<FractureVertex>();
            foreach (var slice in slices)
            {
                var g = new Group();
                g.triangles.AddRange(slice.triangles);
                g.targets.AddRange(slice.targets);
                MeasureConvex(g.triangles, out g.volume, out g.centroid);
                SimplifyFaces(g, target => target < 0 ? target : 0); // 境目はどれも描かないので、まとめて「境目」として扱う
                for (int t = 0; t < g.targets.Count; t++)
                {
                    int face = g.targets[t];
                    if (face >= 0) continue;
                    for (int k = 0; k < 3; k++)
                    {
                        var v = g.triangles[t * 3 + k];
                        v.face = face;
                        visible.Add(v);
                    }
                }
            }

            // 頂点の位置(0.5mm 単位)を共有する三角形同士をつないで、離れた部分に分ける
            int triCount = visible.Count / 3;
            var parent = new int[triCount];
            for (int i = 0; i < triCount; i++) parent[i] = i;
            int Find(int x) { while (parent[x] != x) { parent[x] = parent[parent[x]]; x = parent[x]; } return x; }
            var owner = new Dictionary<Vector3Int, int>();
            for (int t = 0; t < triCount; t++)
                for (int k = 0; k < 3; k++)
                {
                    var key = Vector3Int.RoundToInt((Vector3)visible[t * 3 + k].position * 2000f);
                    if (owner.TryGetValue(key, out int other))
                    {
                        int a = Find(t), b = Find(other);
                        if (a != b) parent[b] = a;
                    }
                    else owner[key] = t;
                }

            var componentOf = new Dictionary<int, List<FractureVertex>>();
            for (int t = 0; t < triCount; t++)
            {
                int root = Find(t);
                if (!componentOf.TryGetValue(root, out var list)) componentOf[root] = list = new List<FractureVertex>();
                list.Add(visible[t * 3]); list.Add(visible[t * 3 + 1]); list.Add(visible[t * 3 + 2]);
            }

            var bodies = new List<Body>(componentOf.Count);
            foreach (var triangles in componentOf.Values)
            {
                MeasureConvex(triangles, out float volume, out Vector3 center);
                if (volume < 1e-6f) continue; // 薄い切れ端だけの部分(1cm 角未満)は捨てる
                var surface = new List<FractureVertex>();
                var cuts = new List<FractureVertex>();
                var local = new FractureVertex[triangles.Count];
                for (int i = 0; i < triangles.Count; i++)
                {
                    var v = triangles[i];
                    if (v.face == FractureVertex.SurfaceFace) surface.Add(v); else cuts.Add(v);
                    v.position -= (float3)center;
                    local[i] = v;
                }
                bodies.Add(new Body
                {
                    mesh = FractureMeshUtility.BuildMeshArrays(surface, cuts, center, worldToSolid),
                    center = center,
                    volume = volume,
                    cells = new[] { new ConvexCell { triangles = local, volume = volume } },
                    colliders = null,
                });
            }
            return bodies;
        }

        // a の隣(境目の面を持つ、生きている別のグループ)を重複なしで集める
        static void CollectNeighbors(Group a, int ia, List<Group> groups, int[] groupOf, List<int> result)
        {
            result.Clear();
            foreach (int target in a.targets)
            {
                if (target < 0) continue;
                int b = groupOf[target];
                if (b == ia || !groups[b].alive || result.Contains(b)) continue;
                result.Add(b);
            }
        }

        // a と b をくっつけても凸か: a の外側の面(b との境目以外)の平面の外に b の頂点が出ず、逆も同じなら凸
        // (へこんだ L 字なら、a の上の面の平面より上に b がはみ出すので統合しない)
        static bool CanMerge(Group a, int ia, Group b, int ib, int[] groupOf)
        {
            EnsureShape(a);
            EnsureShape(b);
            return InsideFaces(a, ib, b, groupOf) && InsideFaces(b, ia, a, groupOf);
        }

        // owner の面(other との境目の面を除く)の平面の内側に、other の頂点が全部あるか
        // 境目の面の頂点は owner の面の上にあるので、他の平面の内側に必ず入る(除かなくてよい)
        static bool InsideFaces(Group owner, int otherIndex, Group other, int[] groupOf)
        {
            foreach (var plane in owner.planes)
            {
                if (IsBoundaryWith(plane, otherIndex, groupOf)) continue; // くっつく面
                foreach (var p in other.points)
                    if (Vector3.Dot(plane.normal, p) - plane.d > ConvexEpsilon) return false;
            }
            return true;
        }

        // 面の三角形が全部 other との境目なら、くっつく面。一部でも別の物(表面・切り口・第三の塊)に面していれば、
        // くっつけた後も外側の面として残るので、判定に使う(その場合 other がはみ出していれば凸にならない)
        static bool IsBoundaryWith(FacePlane plane, int otherIndex, int[] groupOf)
        {
            foreach (int target in plane.targets)
                if (target < 0 || groupOf[target] != otherIndex) return false;
            return true;
        }

        // 判定用の形を作る: 三角形を平面ごとにまとめ(向きは重心から外向き)、頂点は重複を除く
        static void EnsureShape(Group g)
        {
            if (g.planes != null) return;
            g.planes = new List<FacePlane>();
            g.points = new List<Vector3>();
            var seen = new HashSet<Vector3Int>();

            for (int t = 0; t < g.targets.Count; t++)
            {
                Vector3 a = g.triangles[t * 3].position, b = g.triangles[t * 3 + 1].position, c = g.triangles[t * 3 + 2].position;
                // 0.1mm 単位で同じ点をまとめる(三角形ごとに配列を作るとゴミが増えるので1点ずつ)
                if (seen.Add(Vector3Int.RoundToInt(a * 10000f))) g.points.Add(a);
                if (seen.Add(Vector3Int.RoundToInt(b * 10000f))) g.points.Add(b);
                if (seen.Add(Vector3Int.RoundToInt(c * 10000f))) g.points.Add(c);

                Vector3 cross = Vector3.Cross(b - a, c - a);
                float area = cross.magnitude * 0.5f;
                if (area < 1e-9f) continue; // 潰れた三角形は向きが決まらない
                Vector3 normal = cross / (area * 2f);
                if (Vector3.Dot(normal, (a + b + c) / 3f - g.centroid) < 0f) normal = -normal; // 凸なので、重心から外を向く方が外向き
                float d = Vector3.Dot(normal, a);

                FacePlane face = null;
                foreach (var plane in g.planes)
                {
                    Vector3 n = plane.normalSum.normalized;
                    if (Vector3.Dot(n, normal) > 0.999f && Mathf.Abs(plane.dSum / plane.area - d) < 0.001f) { face = plane; break; }
                }
                if (face == null) g.planes.Add(face = new FacePlane());
                face.normalSum += normal * area;
                face.dSum += d * area;
                face.area += area;
                int target = g.targets[t];
                if (!face.targets.Contains(target)) face.targets.Add(target);
            }

            foreach (var plane in g.planes)
            {
                plane.normal = plane.normalSum.normalized;
                plane.d = plane.dSum / plane.area;
            }
        }

        // b を a に吸収する。2つの境目の面は内部になるので消す
        static void Merge(Group a, int ia, Group b, int ib, int[] groupOf)
        {
            for (int i = 0; i < groupOf.Length; i++)
                if (groupOf[i] == ib) groupOf[i] = ia;

            var tris = new List<FractureVertex>(a.triangles.Count + b.triangles.Count);
            var targets = new List<int>(a.targets.Count + b.targets.Count);
            void Keep(Group g)
            {
                for (int t = 0; t < g.targets.Count; t++)
                {
                    int target = g.targets[t];
                    if (target >= 0 && groupOf[target] == ia) continue; // 統合した塊の中の面
                    tris.Add(g.triangles[t * 3]); tris.Add(g.triangles[t * 3 + 1]); tris.Add(g.triangles[t * 3 + 2]);
                    targets.Add(target);
                }
            }
            Keep(a);
            Keep(b);

            float volume = a.volume + b.volume;
            a.centroid = volume > 0f ? (a.centroid * a.volume + b.centroid * b.volume) / volume : a.centroid;
            a.volume = volume;
            a.triangles = tris;
            a.targets = targets;
            a.planes = null; // 形が変わったので判定用の形は作り直す
            a.points = null;
            a.version++;
            a.pristine = false;
            b.alive = false;
            b.planes = null;
            b.points = null;
            b.triangles = null;
            b.targets = null;
        }

        // 立体の体積と重心。頂点の平均を頂点にした四面体に分けて足す
        //   三角形の表裏は、頂点が持つ法線(外向き)と比べて決める。閉じた形なら、へこんでいても正しい体積になる
        //   (外れた破片の形は凸とは限らないので、絶対値を足すだけでは、へこみの分を余計に数えてしまう)
        //   法線がおかしくて結果が 0 以下になった時だけ、凸を前提にした絶対値の和を使う
        internal static void MeasureConvex(List<FractureVertex> triangles, out float volume, out Vector3 centroid)
        {
            volume = 0f;
            centroid = Vector3.zero;
            if (triangles.Count < 3) return;

            Vector3 o = Vector3.zero;
            foreach (var v in triangles) o += (Vector3)v.position;
            o /= triangles.Count;

            float signedSum = 0f, absSum = 0f;
            Vector3 signedWeighted = Vector3.zero, absWeighted = Vector3.zero;
            for (int t = 0; t + 2 < triangles.Count; t += 3)
            {
                Vector3 a = triangles[t].position, b = triangles[t + 1].position, c = triangles[t + 2].position;
                float v = Vector3.Dot(a - o, Vector3.Cross(b - o, c - o)) / 6f;
                Vector3 normal = (Vector3)triangles[t].normal + (Vector3)triangles[t + 1].normal + (Vector3)triangles[t + 2].normal;
                if (Vector3.Dot(Vector3.Cross(b - a, c - a), normal) < 0f) v = -v; // 裏向きに並んだ三角形
                Vector3 tetraCenter = (o + a + b + c) * 0.25f;
                signedSum += v;
                signedWeighted += v * tetraCenter;
                absSum += Mathf.Abs(v);
                absWeighted += Mathf.Abs(v) * tetraCenter;
            }

            if (signedSum > 1e-9f && signedSum <= absSum * 1.0001f)
            {
                volume = signedSum;
                centroid = signedWeighted / signedSum;
            }
            else
            {
                volume = absSum;
                centroid = absSum > 0f ? absWeighted / absSum : o;
            }
        }

        // 凸の塊の当たり判定(各頂点を法線の逆向きに少し動かして縮める。FractureMeshUtility.BuildInsetColliderMesh と同じ考え方)
        static Vector3[] BuildCollider(FractureVertex[] triangles)
        {
            Vector3 min = Vector3.positiveInfinity, max = Vector3.negativeInfinity;
            foreach (var v in triangles) { min = Vector3.Min(min, v.position); max = Vector3.Max(max, v.position); }
            Vector3 size = max - min;
            float inset = Mathf.Min(0.002f, Mathf.Min(size.x, Mathf.Min(size.y, size.z)) * 0.1f);

            var vertices = new Vector3[triangles.Length];
            for (int i = 0; i < triangles.Length; i++)
                vertices[i] = (Vector3)triangles[i].position - (Vector3)triangles[i].normal * inset;
            return vertices; // Mesh にするのはメインスレッド(FractureMeshUtility.CreateColliderMesh)
        }
    }
}
