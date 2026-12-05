using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace ChaosHotel.Physics.Fracture
{
    // 破片の頂点1個分のデータ。位置だけでなく法線とUVも一緒に運ぶことで、
    // 切った後も外側の表面は元の物体と同じテクスチャの貼られ方・陰影のままになる
    //
    // edge: 切り口の頂点が「元の表面との境目(割れた縁)」にどれだけ近いか。1 = 縁、0 = 切り口の内側
    //   断面のシェーダーが、縁を欠けた・汚れた色に、内側を割れたばかりの色にするのに使う(→ FractureMeshUtility.SolidUVChannel)
    //   元の表面の頂点は 1 にしておく(表面のマテリアルは使わないので値は何でもよいが、補間した時に縁の値になるように)
    //
    // face: この頂点の三角形がどの面か(3頂点とも同じ値)。欠けて残った塊を、凸の塊の集まりとして切り直すのに使う(→ ConvexCell)
    //   -1 = 元の表面、-2 = 見えている切り口、0以上 = 同じ物体の何番目の凸の塊との境目(外からは見えない面)
    //   ジョブは三角形を切っても値をそのまま運ぶだけ(切り口として新しく作る面は outCapVertices に分けて出す)
    internal struct FractureVertex
    {
        public const int SurfaceFace = -1;
        public const int CutFace = -2;

        public float3 position;
        public float3 normal;
        public float2 uv;
        public float edge;
        public int face;

        public FractureVertex(float3 position, float3 normal, float2 uv, float edge = 1f, int face = SurfaceFace)
        {
            this.position = position;
            this.normal = normal;
            this.uv = uv;
            this.edge = edge;
            this.face = face;
        }

        // 辺の途中で切られた点は、両端の値を同じ比率で混ぜて求める
        public static FractureVertex Lerp(FractureVertex a, FractureVertex b, float t)
        {
            return new FractureVertex(
                math.lerp(a.position, b.position, t),
                math.normalizesafe(math.lerp(a.normal, b.normal, t)),
                math.lerp(a.uv, b.uv, t),
                math.lerp(a.edge, b.edge, t),
                a.face); // 同じ三角形の頂点同士なので face は同じ
        }
    }

    // ボロノイセル1個分の破片メッシュを計算するジョブ(Burstでネイティブコンパイルされ、ワーカースレッドで並列に走る)
    // やっていることは「元メッシュをセルの平面群でクリップし、切り口に蓋をする」だけ。Mesh自体はメインスレッドで作る
    // CompileSynchronously: エディタで初回だけBurst無しの遅い版で動いてしまうのを防ぐ(テスト時に正しい速さを見るため)
    [BurstCompile(CompileSynchronously = true)]
    internal struct FractureCellJob : IJob
    {
        [ReadOnly] public NativeArray<FractureVertex> triangles; // 元メッシュの全三角形(ワールド座標、3頂点で1つ)
        [ReadOnly] public NativeArray<float4> cellPlanes;        // このセルを作る平面。xyz=外向きの法線、w=距離。内側は dot(p, n) <= w
        [ReadOnly] public NativeArray<int> planeOwners;          // cellPlanes と同じ順番で、その平面が「どの種との二等分面か」。外形の箱の面は -1
        public float3 meshCenter;
        public float meshExtent;                                 // 切断面上に置く大きな四角形の大きさ(元メッシュ全体を覆える長さ)

        public NativeList<FractureVertex> outVertices;           // 結果: 元の表面の部分(ワールド座標)。3頂点で1つの三角形
        public NativeList<FractureVertex> outCapVertices;        // 結果: 切り口の部分。表面と分けて出すのは、断面だけ別のマテリアルにするため(サブメッシュ1)
        public NativeList<int> outNeighbors;                     // 結果: 切り口を共有している(=材料がつながっている)隣のセルの種の番号
        public NativeList<int2> outCapOwners;                    // 結果: 切り口1枚ごとに (その面の向こうの種の番号(箱の面は -1), 頂点数)。outCapVertices と同じ順番
                                                                 // 欠ける壊れ方で、残る塊の内側に隠れる切り口(塊の中のセル同士の面)を描かないために使う

        const float PointEpsilonSq = 0.001f * 0.001f;

        public void Execute()
        {
            var planes = new NativeList<float4>(cellPlanes.Length, Allocator.Temp);
            var keptOwners = new NativeList<int>(cellPlanes.Length, Allocator.Temp); // planes と同じ順番で、その平面の持ち主の種
            var polyVerts = new NativeList<float3>(Allocator.Temp);
            var polyRanges = new NativeList<int2>(Allocator.Temp); // planesと同じ順番で、各面の多角形がpolyVertsのどこにあるか
            var bufA = new NativeList<float3>(16, Allocator.Temp);
            var bufB = new NativeList<float3>(16, Allocator.Temp);

            // 0-a) 実際にはセルに接していない平面(遠くの種との二等分面など)を捨てる
            //      その平面上のセルの面の多角形が空なら形に関係ない。残った平面の多角形は蓋の角を作るのに使うので取っておく
            for (int f = 0; f < cellPlanes.Length; f++)
            {
                BuildFacePolygon(cellPlanes, f, meshCenter, meshExtent, ref bufA, ref bufB);
                if (bufA.Length < 3) continue;
                planes.Add(cellPlanes[f]);
                keptOwners.Add(planeOwners[f]);
                polyRanges.Add(new int2(polyVerts.Length, bufA.Length));
                polyVerts.AddRange(bufA.AsArray());
            }
            if (planes.Length < 4) return; // 閉じた立体にならない(セルが潰れている)

            // 0-b) セルの範囲(AABB)にかすりもしない三角形は計算の対象から外す
            float3 cellMin = polyVerts[0], cellMax = polyVerts[0];
            for (int i = 1; i < polyVerts.Length; i++)
            {
                cellMin = math.min(cellMin, polyVerts[i]);
                cellMax = math.max(cellMax, polyVerts[i]);
            }
            cellMin -= 0.01f;
            cellMax += 0.01f;

            var nearTris = new NativeList<FractureVertex>(Allocator.Temp);
            for (int t = 0; t + 2 < triangles.Length; t += 3)
            {
                float3 a = triangles[t].position, b = triangles[t + 1].position, c = triangles[t + 2].position;
                float3 tMin = math.min(a, math.min(b, c));
                float3 tMax = math.max(a, math.max(b, c));
                if (math.all(tMin <= cellMax) && math.all(tMax >= cellMin))
                {
                    nearTris.Add(triangles[t]); nearTris.Add(triangles[t + 1]); nearTris.Add(triangles[t + 2]);
                }
            }

            // 1) セルの中に残る表面の三角形を求める(全平面で順番にクリップしていくだけ)
            //    物体の完全に内部にあるセルはここで0個になるが、蓋だけで閉じた立体になるのでまだ捨てない
            var soupA = new NativeList<FractureVertex>(nearTris.Length, Allocator.Temp);
            var soupB = new NativeList<FractureVertex>(nearTris.Length, Allocator.Temp);
            soupA.AddRange(nearTris.AsArray());
            for (int p = 0; p < planes.Length; p++)
            {
                soupB.Clear();
                for (int t = 0; t + 2 < soupA.Length; t += 3)
                    ClipTriangle(soupA[t], soupA[t + 1], soupA[t + 2], planes[p], ref soupB);
                var swap = soupA; soupA = soupB; soupB = swap;
            }
            outVertices.AddRange(soupA.AsArray());

            // 2) 各面の切り口に蓋をする。蓋の頂点は次の2種類
            //    - 元の表面がこの面と交わる線(他の全平面で絞り込んだもの)の端点
            //    - この面の多角形の角のうち、物体の内部にあるもの(これが無いと、表面にかからない内側の切り口に蓋ができない)
            //    蓋は半空間の交差=必ず凸多角形なので、点を重心周りの角度で並べるだけで正しい順番になる
            //    前者は元の表面との境目なので edge=1、後者は物体の内部なので edge=0(縁から内側へのグラデーションになる)
            var edges = new NativeList<float3>(Allocator.Temp);
            var edgesTmp = new NativeList<float3>(Allocator.Temp);
            var points = new NativeList<float3>(Allocator.Temp);
            var pointEdge = new NativeList<float>(Allocator.Temp); // points と同じ順番で、各点の edge
            var angles = new NativeList<float>(Allocator.Temp);

            for (int f = 0; f < planes.Length; f++)
            {
                float4 face = planes[f];

                edges.Clear();
                for (int t = 0; t + 2 < nearTris.Length; t += 3)
                    AddCrossingSegment(nearTris[t].position, nearTris[t + 1].position, nearTris[t + 2].position, face, ref edges);

                for (int o = 0; o < planes.Length && edges.Length > 0; o++)
                {
                    if (o == f) continue;
                    ClipSegments(edges, ref edgesTmp, planes[o]);
                    var swap = edges; edges = edgesTmp; edgesTmp = swap;
                }

                points.Clear();
                pointEdge.Clear();
                for (int i = 0; i < edges.Length; i++)
                    AddUniquePoint(ref points, ref pointEdge, edges[i], 1f);

                int2 range = polyRanges[f];
                for (int i = 0; i < range.y; i++)
                {
                    float3 corner = polyVerts[range.x + i];
                    if (IsInsideMesh(corner, triangles))
                        AddUniquePoint(ref points, ref pointEdge, corner, 0f);
                }

                if (points.Length < 3) continue;
                SortAroundCentroid(ref points, ref pointEdge, ref angles, face.xyz);
                int before = outCapVertices.Length;
                EmitCap(points, pointEdge, face.xyz, ref outCapVertices);
                outCapOwners.Add(new int2(keptOwners[f], outCapVertices.Length - before));

                // 切り口がある面 = 隣のセルと材料を挟んで接している面。その面の持ち主の種が隣のセル
                // (外形の箱の面(-1)や、物体の外の空間でしか接していない二等分面は数えない)
                if (keptOwners[f] >= 0) outNeighbors.Add(keptOwners[f]);
            }
        }

        // 面の法線に垂直な2本の軸(切り口のUV投影や、角度で並べる時の基準に使う)
        static void PlaneBasis(float3 normal, out float3 u, out float3 v)
        {
            float3 up = math.abs(normal.y) < 0.99f ? new float3(0f, 1f, 0f) : new float3(1f, 0f, 0f);
            u = math.normalize(math.cross(normal, up));
            v = math.normalize(math.cross(normal, u));
        }

        // planes[f]の平面上に大きな四角形を置き、他の全平面の内側だけ残るように切る(=セルのその面の多角形)。結果はpolyに入る
        static void BuildFacePolygon(NativeArray<float4> planes, int f, float3 center, float extent,
            ref NativeList<float3> poly, ref NativeList<float3> tmp)
        {
            float3 n = planes[f].xyz;
            float d = planes[f].w;
            float3 c = center - n * (math.dot(center, n) - d); // 中心を平面上に投影
            PlaneBasis(n, out float3 u, out float3 v);

            poly.Clear();
            poly.Add(c + (-u - v) * extent);
            poly.Add(c + ( u - v) * extent);
            poly.Add(c + ( u + v) * extent);
            poly.Add(c + (-u + v) * extent);

            for (int o = 0; o < planes.Length && poly.Length > 0; o++)
            {
                if (o == f) continue;
                ClipPolygon(poly, ref tmp, planes[o]);
                var swap = poly; poly = tmp; tmp = swap;
            }
        }

        // 多角形を平面で切って内側だけ残す(Sutherland-Hodgman)
        static void ClipPolygon(NativeList<float3> src, ref NativeList<float3> dst, float4 plane)
        {
            dst.Clear();
            int count = src.Length;
            for (int i = 0; i < count; i++)
            {
                float3 cur = src[i];
                float3 next = src[(i + 1) % count];
                float dc = math.dot(cur, plane.xyz) - plane.w;
                float dn = math.dot(next, plane.xyz) - plane.w;

                if (dc <= 0f) dst.Add(cur);
                if ((dc <= 0f) != (dn <= 0f))
                    dst.Add(math.lerp(cur, next, dc / (dc - dn)));
            }
        }

        // 三角形を平面で切って内側だけ残す。残った部分(三角形か四角形)を三角形にしてoutputに足す
        // 切られた点の法線とUVも、元の辺の両端から補間して引き継ぐ
        static void ClipTriangle(FractureVertex a, FractureVertex b, FractureVertex c, float4 plane, ref NativeList<FractureVertex> output)
        {
            var verts = new FixedList128Bytes<FractureVertex>();
            verts.Add(a); verts.Add(b); verts.Add(c);
            var dist = new FixedList32Bytes<float>();
            dist.Add(math.dot(a.position, plane.xyz) - plane.w);
            dist.Add(math.dot(b.position, plane.xyz) - plane.w);
            dist.Add(math.dot(c.position, plane.xyz) - plane.w);

            int insideCount = 0;
            for (int i = 0; i < 3; i++) if (dist[i] <= 0f) insideCount++;
            if (insideCount == 3) { output.Add(a); output.Add(b); output.Add(c); return; }
            if (insideCount == 0) return;

            var inside = new FixedList512Bytes<FractureVertex>();
            for (int i = 0; i < 3; i++)
            {
                int next = (i + 1) % 3;
                if (dist[i] <= 0f) inside.Add(verts[i]);
                if ((dist[i] <= 0f) != (dist[next] <= 0f))
                    inside.Add(FractureVertex.Lerp(verts[i], verts[next], dist[i] / (dist[i] - dist[next])));
            }

            for (int i = 1; i < inside.Length - 1; i++)
            {
                output.Add(inside[0]); output.Add(inside[i]); output.Add(inside[i + 1]);
            }
        }

        // 三角形が平面をまたいでいれば、平面上を通る線分(2点)をedgesに足す
        static void AddCrossingSegment(float3 a, float3 b, float3 c, float4 plane, ref NativeList<float3> edges)
        {
            var verts = new FixedList64Bytes<float3>();
            verts.Add(a); verts.Add(b); verts.Add(c);
            var dist = new FixedList32Bytes<float>();
            dist.Add(math.dot(a, plane.xyz) - plane.w);
            dist.Add(math.dot(b, plane.xyz) - plane.w);
            dist.Add(math.dot(c, plane.xyz) - plane.w);

            var cross = new FixedList64Bytes<float3>();
            for (int i = 0; i < 3; i++)
            {
                int next = (i + 1) % 3;
                if ((dist[i] <= 0f) != (dist[next] <= 0f))
                    cross.Add(math.lerp(verts[i], verts[next], dist[i] / (dist[i] - dist[next])));
            }

            if (cross.Length == 2)
            {
                edges.Add(cross[0]); edges.Add(cross[1]);
            }
        }

        // 線分(2点ずつ)を平面で切って内側の部分だけ残す
        static void ClipSegments(NativeList<float3> src, ref NativeList<float3> dst, float4 plane)
        {
            dst.Clear();
            for (int i = 0; i + 1 < src.Length; i += 2)
            {
                float3 p0 = src[i], p1 = src[i + 1];
                float d0 = math.dot(p0, plane.xyz) - plane.w;
                float d1 = math.dot(p1, plane.xyz) - plane.w;
                bool in0 = d0 <= 0f, in1 = d1 <= 0f;

                if (in0 && in1) { dst.Add(p0); dst.Add(p1); continue; }
                if (!in0 && !in1) continue;

                float3 cross = math.lerp(p0, p1, d0 / (d0 - d1));
                if (in0) { dst.Add(p0); dst.Add(cross); }
                else { dst.Add(cross); dst.Add(p1); }
            }
        }

        // 近すぎる点は1つにまとめる。同じ点が縁と内部の両方から来たら、縁(大きい方)を残す
        static void AddUniquePoint(ref NativeList<float3> points, ref NativeList<float> pointEdge, float3 p, float edge)
        {
            for (int i = 0; i < points.Length; i++)
            {
                if (math.distancesq(points[i], p) >= PointEpsilonSq) continue;
                pointEdge[i] = math.max(pointEdge[i], edge);
                return;
            }
            points.Add(p);
            pointEdge.Add(edge);
        }

        // 点が閉じたメッシュの内部にあるか。レイを1本飛ばして表面と交わる回数が奇数なら内部
        static bool IsInsideMesh(float3 point, NativeArray<FractureVertex> triangles)
        {
            float3 dir = new float3(0.5773f, 0.5774f, 0.5771f); // 辺や頂点にぴったり当たりにくい半端な向き
            int hits = 0;
            for (int t = 0; t + 2 < triangles.Length; t += 3)
                if (RayHitsTriangle(point, dir, triangles[t].position, triangles[t + 1].position, triangles[t + 2].position)) hits++;
            return (hits & 1) == 1;
        }

        // Möller–Trumboreのレイ-三角形交差判定(レイの前方で当たったらtrue)
        static bool RayHitsTriangle(float3 origin, float3 dir, float3 a, float3 b, float3 c)
        {
            float3 e1 = b - a, e2 = c - a;
            float3 p = math.cross(dir, e2);
            float det = math.dot(e1, p);
            if (math.abs(det) < 1e-9f) return false;

            float invDet = 1f / det;
            float3 t = origin - a;
            float bu = math.dot(t, p) * invDet;
            if (bu < 0f || bu > 1f) return false;

            float3 q = math.cross(t, e1);
            float bv = math.dot(dir, q) * invDet;
            if (bv < 0f || bu + bv > 1f) return false;

            return math.dot(e2, q) * invDet > 1e-6f;
        }

        // 点群を重心から見た角度の順に並べる(点は数個〜十数個なので挿入ソートで十分)。pointEdge も同じ順に並べ替える
        static void SortAroundCentroid(ref NativeList<float3> points, ref NativeList<float> pointEdge, ref NativeList<float> angles, float3 normal)
        {
            float3 centroid = float3.zero;
            for (int i = 0; i < points.Length; i++) centroid += points[i];
            centroid /= points.Length;

            PlaneBasis(normal, out float3 u, out float3 v);

            angles.Clear();
            for (int i = 0; i < points.Length; i++)
            {
                float3 dlt = points[i] - centroid;
                angles.Add(math.atan2(math.dot(dlt, v), math.dot(dlt, u)));
            }

            for (int i = 1; i < points.Length; i++)
            {
                float3 p = points[i];
                float e = pointEdge[i];
                float a = angles[i];
                int j = i - 1;
                while (j >= 0 && angles[j] > a)
                {
                    points[j + 1] = points[j];
                    pointEdge[j + 1] = pointEdge[j];
                    angles[j + 1] = angles[j];
                    j--;
                }
                points[j + 1] = p;
                pointEdge[j + 1] = e;
                angles[j + 1] = a;
            }
        }

        // 並べた点を重心から扇状に三角分割して蓋にする。三角形の向きはNewellの方法で全頂点から求めて、面の外向きに揃える
        // 切り口は元メッシュに無かった面なので、法線は面の外向き、UVは面に沿った平面投影(1m=UV1)にする
        // 重心は切り口の内側なので edge=0。縁の点(edge=1)との間が補間されて、縁から内側へのグラデーションになる
        static void EmitCap(NativeList<float3> loop, NativeList<float> loopEdge, float3 faceNormal, ref NativeList<FractureVertex> output)
        {
            int n = loop.Length;
            float3 centroid = float3.zero;
            float3 newell = float3.zero;
            for (int i = 0; i < n; i++)
            {
                float3 cur = loop[i];
                float3 next = loop[(i + 1) % n];
                centroid += cur;
                newell.x += (cur.y - next.y) * (cur.z + next.z);
                newell.y += (cur.z - next.z) * (cur.x + next.x);
                newell.z += (cur.x - next.x) * (cur.y + next.y);
            }
            centroid /= n;
            bool flip = math.dot(newell, faceNormal) < 0f;

            PlaneBasis(faceNormal, out float3 u, out float3 v);
            FractureVertex CapVertex(float3 p, float e) => new FractureVertex(p, faceNormal, new float2(math.dot(p, u), math.dot(p, v)), e);

            for (int i = 0; i < n; i++)
            {
                int next = (i + 1) % n;
                var b = CapVertex(loop[i], loopEdge[i]);
                var c = CapVertex(loop[next], loopEdge[next]);
                output.Add(CapVertex(centroid, 0f));
                if (flip) { output.Add(c); output.Add(b); }
                else { output.Add(b); output.Add(c); }
            }
        }
    }
}
