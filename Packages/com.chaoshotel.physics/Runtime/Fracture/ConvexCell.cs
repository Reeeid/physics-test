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
    public sealed class ConvexCell
    {
        public FractureVertex[] triangles;
        public float volume;
    }

    // 凸の塊の集まりから、1つの物(破片・残った塊)に必要なものをまとめて作る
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

            public void Add(FractureVertex a, FractureVertex b, FractureVertex c, int target)
            {
                triangles.Add(a); triangles.Add(b); triangles.Add(c);
                targets.Add(target);
            }
        }

        internal struct Body
        {
            public Mesh mesh;            // 表面(サブメッシュ0)+ 見えている切り口(サブメッシュ1)。中心が原点
            public Vector3 center;       // 割れた瞬間のワールド座標
            public float volume;
            public ConvexCell[] cells;   // 次に割る時のための凸の塊(中心が原点)
            public Mesh[] colliders;     // 凸の塊ごとの当たり判定(中心基準、2mm 内側に縮めてある)
        }

        // 統合中の凸の塊
        sealed class Group
        {
            public List<FractureVertex> triangles = new List<FractureVertex>();
            public List<int> targets = new List<int>(); // 切れ端の番号のまま持つ(どのグループかは groupOf で引く)
            public float volume;
            public Vector3 centroid;
            public bool alive = true;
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
                MeasureConvex(g.triangles, out g.volume, out g.centroid);
                groups.Add(g);
                groupOf[i] = i;
            }

            // 1. 統合: 隣り合う(境目の面を持つ)2つが、くっつけても凸なら1つにする。統合できなくなるまで繰り返す
            //    判定は「隣のグループ1つにつき1回」。統合できなかった組は、どちらかの中身が変わるまで判定し直さない
            //    (以前は境目の三角形1枚ごとに同じ組を何度も判定していて、凸の塊が多い物で数秒かかった)
            var mergeScope = MergeMarker.Auto();
            var failed = new Dictionary<long, (int, int)>(); // (小さい番号, 大きい番号) → 失敗した時の両者の version
            var neighbors = new List<int>();
            bool mergedAny = true;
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
            var colliders = new Mesh[count];
            var surface = new List<FractureVertex>();
            var cuts = new List<FractureVertex>();
            for (int g = 0; g < groups.Count; g++)
            {
                if (finalIndex[g] < 0) continue;
                var group = groups[g];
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
                mesh = FractureMeshUtility.BuildMesh(surface, cuts, center, worldToSolid),
                center = center,
                volume = volume,
                cells = cells,
                colliders = colliders,
            };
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
                foreach (var p in new[] { a, b, c })
                    if (seen.Add(Vector3Int.RoundToInt(p * 10000f))) g.points.Add(p); // 0.1mm 単位で同じ点をまとめる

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
            b.alive = false;
            b.planes = null;
            b.points = null;
            b.triangles = null;
            b.targets = null;
        }

        // 凸の立体の体積と重心。頂点の平均(凸なので必ず内部)を頂点にした四面体に分けて足す
        // 三角形の向き(表裏)が揃っていなくても、四面体ごとに絶対値をとれば凸なら正しい
        internal static void MeasureConvex(List<FractureVertex> triangles, out float volume, out Vector3 centroid)
        {
            volume = 0f;
            centroid = Vector3.zero;
            if (triangles.Count < 3) return;

            Vector3 o = Vector3.zero;
            foreach (var v in triangles) o += (Vector3)v.position;
            o /= triangles.Count;

            Vector3 weighted = Vector3.zero;
            for (int t = 0; t + 2 < triangles.Count; t += 3)
            {
                Vector3 a = triangles[t].position, b = triangles[t + 1].position, c = triangles[t + 2].position;
                float v = Mathf.Abs(Vector3.Dot(a - o, Vector3.Cross(b - o, c - o))) / 6f;
                volume += v;
                weighted += v * (o + a + b + c) * 0.25f;
            }
            centroid = volume > 0f ? weighted / volume : o;
        }

        // 凸の塊の当たり判定(各頂点を法線の逆向きに少し動かして縮める。FractureMeshUtility.BuildInsetColliderMesh と同じ考え方)
        static Mesh BuildCollider(FractureVertex[] triangles)
        {
            Vector3 min = Vector3.positiveInfinity, max = Vector3.negativeInfinity;
            foreach (var v in triangles) { min = Vector3.Min(min, v.position); max = Vector3.Max(max, v.position); }
            Vector3 size = max - min;
            float inset = Mathf.Min(0.002f, Mathf.Min(size.x, Mathf.Min(size.y, size.z)) * 0.1f);

            var vertices = new Vector3[triangles.Length];
            var indices = new int[triangles.Length];
            for (int i = 0; i < triangles.Length; i++)
            {
                vertices[i] = (Vector3)triangles[i].position - (Vector3)triangles[i].normal * inset;
                indices[i] = i;
            }
            var mesh = new Mesh();
            if (vertices.Length > 65535) mesh.indexFormat = UnityEngine.Rendering.IndexFormat.UInt32;
            mesh.vertices = vertices;
            mesh.triangles = indices;
            return mesh;
        }
    }
}
