using System.Collections.Generic;
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;

namespace ChaosHotel.Physics.Fracture
{
    // 破片のメッシュ作りで共通して使う道具
    public static class FractureMeshUtility
    {
        // 元メッシュの頂点を、位置・法線・UVのセットとしてワールド座標に変換する
        // 法線やUVを持たないメッシュの場合は、法線は空のまま(三角形を作る時に面の向きで補う)、UVは0にする
        public static FractureVertex[] GetWorldVertices(Transform transform, Mesh mesh)
        {
            var localVerts = mesh.vertices;
            var localNormals = mesh.normals;
            var uvs = mesh.uv;
            bool hasNormals = localNormals.Length == localVerts.Length;
            bool hasUVs = uvs.Length == localVerts.Length;

            // 拡大縮小が縦横で違う物体でも法線が正しく傾くよう、法線は逆転置行列で変換する
            Matrix4x4 normalMatrix = transform.localToWorldMatrix.inverse.transpose;

            var result = new FractureVertex[localVerts.Length];
            for (int i = 0; i < localVerts.Length; i++)
            {
                Vector3 normal = hasNormals ? normalMatrix.MultiplyVector(localNormals[i]).normalized : Vector3.zero;
                Vector2 uv = hasUVs ? uvs[i] : Vector2.zero;
                result[i] = new FractureVertex(transform.TransformPoint(localVerts[i]), normal, uv);
            }
            return result;
        }

        // インデックス付きの頂点を「3頂点で1三角形」の並びに展開する(ジョブに渡す形)
        // 法線を持たないメッシュは、三角形の面の向きを法線として使う
        public static NativeArray<FractureVertex> BuildTriangleArray(FractureVertex[] vertices, int[] triangleIndices, Allocator allocator)
        {
            var triangles = new NativeArray<FractureVertex>(triangleIndices.Length - triangleIndices.Length % 3, allocator);
            for (int t = 0; t + 2 < triangles.Length; t += 3)
            {
                var a = vertices[triangleIndices[t]];
                var b = vertices[triangleIndices[t + 1]];
                var c = vertices[triangleIndices[t + 2]];

                if (math.lengthsq(a.normal) < 0.5f || math.lengthsq(b.normal) < 0.5f || math.lengthsq(c.normal) < 0.5f)
                {
                    float3 faceNormal = math.normalizesafe(math.cross(b.position - a.position, c.position - a.position));
                    a.normal = faceNormal; b.normal = faceNormal; c.normal = faceNormal;
                }
                triangles[t] = a; triangles[t + 1] = b; triangles[t + 2] = c;
            }
            return triangles;
        }

        // ジョブの結果(3頂点で1三角形のワールド座標)から、破片の中心を原点にしたMeshを作る
        // 法線とUVはジョブが元メッシュから引き継いだものをそのまま使う(外側は元の見た目、切り口は平面投影)
        public static Mesh BuildMesh(NativeList<FractureVertex> output, out Vector3 center)
        {
            int count = output.Length - output.Length % 3;
            float3 sum = float3.zero;
            for (int i = 0; i < count; i++) sum += output[i].position;
            center = sum / count;

            var vertices = new Vector3[count];
            var normals = new Vector3[count];
            var uvs = new Vector2[count];
            var indices = new int[count];
            for (int i = 0; i < count; i++)
            {
                vertices[i] = (Vector3)output[i].position - center;
                normals[i] = output[i].normal;
                uvs[i] = output[i].uv;
                indices[i] = i;
            }

            var mesh = new Mesh();
            if (count > 65535) mesh.indexFormat = UnityEngine.Rendering.IndexFormat.UInt32; // 頂点が多い時は32bitインデックスにする
            mesh.vertices = vertices;
            mesh.normals = normals;
            mesh.uv = uvs;
            mesh.triangles = indices;
            mesh.RecalculateBounds();
            return mesh;
        }

        // 当たり判定用に、見た目のメッシュを少しだけ内側に縮めたメッシュを作る
        // ぴったり噛み合った破片同士が、接触判定の余白の分だけ生成時に押し合って震えないようにするため
        // 各頂点を法線の逆向きに動かすだけで、凸包にした時に全体がほぼ均等に内側へ縮む
        public static Mesh BuildInsetColliderMesh(Mesh visualMesh)
        {
            const float maxInset = 0.002f; // 2mm
            Vector3 size = visualMesh.bounds.size;
            float inset = Mathf.Min(maxInset, Mathf.Min(size.x, Mathf.Min(size.y, size.z)) * 0.1f); // 薄い破片が潰れないように上限を設ける

            var vertices = visualMesh.vertices;
            var normals = visualMesh.normals;
            for (int i = 0; i < vertices.Length; i++)
                vertices[i] -= normals[i] * inset;

            var colliderMesh = new Mesh();
            if (vertices.Length > 65535) colliderMesh.indexFormat = UnityEngine.Rendering.IndexFormat.UInt32;
            colliderMesh.vertices = vertices;
            colliderMesh.triangles = visualMesh.triangles;
            return colliderMesh;
        }

        // 簡易的な平面投影UV(元のUVが無い、新しく作った形用)
        public static Vector2[] GeneratePlanarUVs(List<Vector3> localVerts)
        {
            var uvs = new Vector2[localVerts.Count];
            for (int i = 0; i < localVerts.Count; i++)
                uvs[i] = new Vector2(localVerts[i].x, localVerts[i].z);
            return uvs;
        }

        // ランダムな点から凸包(convex hull)を計算して多面体のメッシュを作る(点は十数個なので総当たりの単純な実装で十分)
        // 3点の組み合わせごとに「他の全ての点がその平面の片側にあるか」を調べ、そうなら凸包の表面の面とみなす
        public static Mesh BuildConvexHullMesh(Vector3[] points)
        {
            var vertices = new List<Vector3>();
            var triangles = new List<int>();
            int n = points.Length;

            for (int i = 0; i < n; i++)
            for (int j = i + 1; j < n; j++)
            for (int k = j + 1; k < n; k++)
            {
                Vector3 a = points[i], b = points[j], c = points[k];
                Vector3 normal = Vector3.Cross(b - a, c - a);
                if (normal.sqrMagnitude < 1e-8f) continue;

                int side = 0;
                bool isFace = true;
                for (int m = 0; m < n; m++)
                {
                    if (m == i || m == j || m == k) continue;

                    float d = Vector3.Dot(normal, points[m] - a);
                    if (Mathf.Abs(d) < 1e-5f) continue;

                    int s = d > 0f ? 1 : -1;
                    if (side == 0) side = s;
                    else if (s != side) { isFace = false; break; }
                }

                if (!isFace) continue;

                // 法線が外向きになる順番で三角形を足す
                int baseIndex = vertices.Count;
                if (side > 0) { vertices.Add(a); vertices.Add(c); vertices.Add(b); }
                else { vertices.Add(a); vertices.Add(b); vertices.Add(c); }
                triangles.Add(baseIndex);
                triangles.Add(baseIndex + 1);
                triangles.Add(baseIndex + 2);
            }

            var mesh = new Mesh();
            mesh.vertices = vertices.ToArray();
            mesh.triangles = triangles.ToArray();
            mesh.uv = GeneratePlanarUVs(vertices);
            mesh.RecalculateNormals();
            mesh.RecalculateBounds();
            return mesh;
        }
    }
}
