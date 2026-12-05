using System.Collections.Generic;
using UnityEngine;

namespace ChaosHotel.Physics.Fracture
{
    // ガラスの割れ方: 板を衝突点中心の2Dボロノイで割り、各セルを厚み方向に押し出して薄い破片にする
    // 3Dの切り出しより計算が軽いので、ジョブを使わず即座に終わる
    internal static class GlassFracture
    {
        public static List<FracturePiece> Build(Vector3 impactPoint, Bounds bounds, int siteCount)
        {
            Vector3 size = bounds.size;

            // ガラス板は普通どれか1軸(厚み)だけ薄いはずなので、一番短い軸を厚み方向として扱う
            int thicknessAxis = 0;
            if (size[1] < size[thicknessAxis]) thicknessAxis = 1;
            if (size[2] < size[thicknessAxis]) thicknessAxis = 2;
            int axisA = (thicknessAxis + 1) % 3;
            int axisB = (thicknessAxis + 2) % 3;

            float halfThickness = size[thicknessAxis] * 0.5f;
            float w = size[axisA];
            float h = size[axisB];

            // 衝突点を板の平面上の2D座標に変換(板の外にはみ出さないようclampする)
            Vector3 localImpact = impactPoint - bounds.center;
            Vector2 impact2D = new Vector2(
                Mathf.Clamp(localImpact[axisA], -w * 0.5f, w * 0.5f),
                Mathf.Clamp(localImpact[axisB], -h * 0.5f, h * 0.5f));

            // 衝突点そのものを1つ目の「ひびの種」にして、残りは衝突点の周りに偏って広げる
            // (Random.valueを2乗することで、距離が近いほど種が密集する=衝突点周りが細かく割れる)
            float maxDist = Mathf.Sqrt(w * w + h * h);
            var sites = new List<Vector2> { impact2D };
            for (int i = 1; i < siteCount; i++)
            {
                float angle = Random.Range(0f, Mathf.PI * 2f);
                float dist = maxDist * Mathf.Pow(Random.value, 2f);
                Vector2 p = impact2D + new Vector2(Mathf.Cos(angle), Mathf.Sin(angle)) * dist;
                p.x = Mathf.Clamp(p.x, -w * 0.5f, w * 0.5f);
                p.y = Mathf.Clamp(p.y, -h * 0.5f, h * 0.5f);
                sites.Add(p);
            }

            // 板の外形(四角形)を、種の数だけボロノイ図的に切り分ける
            var rect = new List<Vector2>
            {
                new Vector2(-w * 0.5f, -h * 0.5f),
                new Vector2(w * 0.5f, -h * 0.5f),
                new Vector2(w * 0.5f, h * 0.5f),
                new Vector2(-w * 0.5f, h * 0.5f),
            };

            var pieces = new List<FracturePiece>();
            for (int i = 0; i < sites.Count; i++)
            {
                var cell = ClipToVoronoiCell(rect, i, sites);
                if (cell.Count < 3) continue; // クリップ結果が潰れて面にならなかった場合はスキップ

                Vector2 centroid2D = PolygonCentroid(cell);
                var localCell = new List<Vector2>(cell.Count);
                foreach (var p in cell)
                    localCell.Add(p - centroid2D); // メッシュ自体は重心を原点にしたローカル座標で作る

                float volume = PolygonArea(cell) * size[thicknessAxis];
                Mesh mesh = BuildExtrudedMesh(localCell, halfThickness, thicknessAxis, axisA, axisB);
                Vector3 center = bounds.center + To3D(centroid2D, 0f, thicknessAxis, axisA, axisB);
                pieces.Add(new FracturePiece(mesh, center, volume));
            }
            return pieces;
        }

        // rectを「sites[siteIndex]に一番近い領域」まで、他の全ての種との境界線で順番に切り取っていく(=ボロノイ図の1セル)
        static List<Vector2> ClipToVoronoiCell(List<Vector2> rect, int siteIndex, List<Vector2> sites)
        {
            var polygon = new List<Vector2>(rect);
            for (int i = 0; i < sites.Count; i++)
            {
                if (i == siteIndex) continue;
                polygon = ClipPolygonByBisector(polygon, sites[siteIndex], sites[i]);
                if (polygon.Count == 0) break;
            }
            return polygon;
        }

        // polygonを、2点p,qの垂直二等分線で切って「pに近い側」だけを残す(Sutherland-Hodgmanのハーフプレーン版)
        static List<Vector2> ClipPolygonByBisector(List<Vector2> polygon, Vector2 p, Vector2 q)
        {
            Vector2 mid = (p + q) * 0.5f;
            Vector2 dir = (q - p).normalized; // この方向に進むとqに近づく

            var result = new List<Vector2>();
            int n = polygon.Count;
            for (int i = 0; i < n; i++)
            {
                Vector2 cur = polygon[i];
                Vector2 next = polygon[(i + 1) % n];

                float curSide = Vector2.Dot(cur - mid, dir);
                float nextSide = Vector2.Dot(next - mid, dir);
                bool curInside = curSide <= 0f; // pに近い側(マイナス側)を残す
                bool nextInside = nextSide <= 0f;

                if (curInside) result.Add(cur);
                if (curInside != nextInside)
                    result.Add(Vector2.Lerp(cur, next, curSide / (curSide - nextSide))); // 境界線をまたぐ辺は交点を足す
            }
            return result;
        }

        static float PolygonArea(List<Vector2> polygon)
        {
            float area = 0f;
            int n = polygon.Count;
            for (int i = 0; i < n; i++)
            {
                Vector2 a = polygon[i];
                Vector2 b = polygon[(i + 1) % n];
                area += a.x * b.y - b.x * a.y; // シューレースの公式
            }
            return Mathf.Abs(area) * 0.5f;
        }

        static Vector2 PolygonCentroid(List<Vector2> polygon)
        {
            Vector2 sum = Vector2.zero;
            foreach (var p in polygon) sum += p;
            return sum / polygon.Count;
        }

        // 2D座標(axisA, axisB方向)と厚み方向の深さから、3Dのローカル座標を組み立てる
        static Vector3 To3D(Vector2 p, float depth, int thicknessAxis, int axisA, int axisB)
        {
            Vector3 v = Vector3.zero;
            v[axisA] = p.x;
            v[axisB] = p.y;
            v[thicknessAxis] = depth;
            return v;
        }

        // 2Dの凸多角形を、厚み方向に±halfThicknessだけ押し出して薄い板状の3Dメッシュにする
        static Mesh BuildExtrudedMesh(List<Vector2> polygon, float halfThickness, int thicknessAxis, int axisA, int axisB)
        {
            int n = polygon.Count;
            var vertices = new List<Vector3>();
            var triangles = new List<int>();

            for (int i = 0; i < n; i++) vertices.Add(To3D(polygon[i], halfThickness, thicknessAxis, axisA, axisB));  // 表面(index 0~n-1)
            for (int i = 0; i < n; i++) vertices.Add(To3D(polygon[i], -halfThickness, thicknessAxis, axisA, axisB)); // 裏面(index n~2n-1)

            // 表面(扇状に三角分割。凸多角形なので頂点0から全部繋げば必ず正しく割れる)
            for (int i = 1; i < n - 1; i++) { triangles.Add(0); triangles.Add(i); triangles.Add(i + 1); }
            // 裏面(表面と向きを反転させて追加)
            for (int i = 1; i < n - 1; i++) { triangles.Add(n); triangles.Add(n + i + 1); triangles.Add(n + i); }
            // 側面(表と裏の対応する辺同士を四角形(2枚の三角形)で繋ぐ)
            for (int i = 0; i < n; i++)
            {
                int next = (i + 1) % n;
                int a = i, b = next, c = n + next, d = n + i;
                triangles.Add(a); triangles.Add(b); triangles.Add(c);
                triangles.Add(a); triangles.Add(c); triangles.Add(d);
            }

            var mesh = new Mesh();
            mesh.vertices = vertices.ToArray();
            mesh.triangles = triangles.ToArray();
            mesh.uv = FractureMeshUtility.GeneratePlanarUVs(vertices);
            mesh.RecalculateNormals();
            mesh.RecalculateBounds();
            return mesh;
        }
    }
}
