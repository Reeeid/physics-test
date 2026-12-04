using System.Collections.Generic;
using Unity.Mathematics;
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
        }

        // 切れ端をまとめて1つの物にする
        //   1. くっつけても凸のままの隣同士を1つの凸の塊に統合する(当たり判定の数を減らす)
        //      穴から遠い所は元の形と同じく凸なので、ほとんどが1つに戻る。穴の周りだけが分かれたまま残る
        //   2. 凸の塊同士の境目の面は外から見えないので、見た目のメッシュには入れない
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
            bool mergedAny = true;
            for (int pass = 0; mergedAny && pass < n; pass++)
            {
                mergedAny = false;
                for (int a = 0; a < groups.Count; a++)
                {
                    var ga = groups[a];
                    if (!ga.alive) continue;
                    for (int t = 0; t < ga.targets.Count; t++)
                    {
                        int target = ga.targets[t];
                        if (target < 0) continue;
                        int b = groupOf[target];
                        if (b == a || !groups[b].alive) continue;
                        if (!CanMerge(ga, a, groups[b], b, groupOf)) continue;

                        Merge(ga, a, groups[b], b, groupOf);
                        mergedAny = true;
                        break; // ga の中身が変わったので、最初から見直す
                    }
                }
            }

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

        // a と b をくっつけても凸か: a の外側の面(b との境目以外)の平面の外に b の頂点が出ず、逆も同じなら凸
        // (へこんだ L 字なら、a の上の面の平面より上に b がはみ出すので統合しない)
        static bool CanMerge(Group a, int ia, Group b, int ib, int[] groupOf)
        {
            return InsideFaces(a, ib, b, ia, groupOf) && InsideFaces(b, ia, a, ib, groupOf);
        }

        // owner の面(other との境目を除く)の平面の内側に、other の頂点(owner との境目を除く三角形の頂点)が全部あるか
        static bool InsideFaces(Group owner, int otherIndex, Group other, int ownerIndex, int[] groupOf)
        {
            for (int t = 0; t < owner.targets.Count; t++)
            {
                int target = owner.targets[t];
                if (target >= 0 && groupOf[target] == otherIndex) continue; // 境目の面(くっつく面)

                Vector3 a = owner.triangles[t * 3].position, b = owner.triangles[t * 3 + 1].position, c = owner.triangles[t * 3 + 2].position;
                Vector3 normal = Vector3.Cross(b - a, c - a);
                if (normal.sqrMagnitude < 1e-12f) continue; // 潰れた三角形は向きが決まらない
                normal.Normalize();
                if (Vector3.Dot(normal, a - owner.centroid) < 0f) normal = -normal; // 凸なので、重心から外を向く方が外向き
                float d = Vector3.Dot(normal, a);

                for (int u = 0; u < other.targets.Count; u++)
                {
                    int ot = other.targets[u];
                    if (ot >= 0 && groupOf[ot] == ownerIndex) continue;
                    for (int k = 0; k < 3; k++)
                        if (Vector3.Dot(normal, other.triangles[u * 3 + k].position) - d > ConvexEpsilon) return false;
                }
            }
            return true;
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
            b.alive = false;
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
