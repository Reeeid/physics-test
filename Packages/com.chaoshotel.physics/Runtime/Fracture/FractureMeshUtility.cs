using System.Collections.Generic;
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;

namespace ChaosHotel.Physics.Fracture
{
    // 破片のメッシュ作りで共通して使う道具
    internal static class FractureMeshUtility
    {
        // 破片のメッシュの UV チャンネル3(TEXCOORD3)に入れる値: xyz = 元の物体の座標(m)、w = 縁からの近さ(1=縁、0=切り口の内側)
        //
        // 断面のシェーダーが「立体テクスチャ」(木の年輪、石の骨材など、3D座標から模様を作るもの)を描くための座標。
        // 元の物体のローカル軸・メートル単位で、破片が動いても、さらに割れても値は変わらないので、
        // どこで何回割っても切り口の模様が物体の中でつながる(破片を組み合わせると元の模様に戻る)。
        // チャンネル1(ライトマップ)と2を避けて3を使う
        public const int SolidUVChannel = 3;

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
        // サブメッシュ0 = 元の表面(surface)、サブメッシュ1 = 切り口(caps)。切り口だけ別のマテリアル(断面用)を割り当てられる
        // worldToSolid: 割れた瞬間のワールド座標 → 元の物体の座標。UV チャンネル3 に書く(→ SolidUVChannel)
        public static Mesh BuildMesh(NativeList<FractureVertex> surface, NativeList<FractureVertex> caps, Matrix4x4 worldToSolid, out Vector3 center)
        {
            int surfaceCount = surface.Length - surface.Length % 3;
            int capCount = caps.Length - caps.Length % 3;
            int count = surfaceCount + capCount;

            float3 sum = float3.zero;
            for (int i = 0; i < surfaceCount; i++) sum += surface[i].position;
            for (int i = 0; i < capCount; i++) sum += caps[i].position;
            center = count > 0 ? (Vector3)(sum / count) : Vector3.zero;

            var s = new List<FractureVertex>(surfaceCount);
            for (int i = 0; i < surfaceCount; i++) s.Add(surface[i]);
            var k = new List<FractureVertex>(capCount);
            for (int i = 0; i < capCount; i++) k.Add(caps[i]);
            return BuildMesh(s, k, center, worldToSolid);
        }

        // 中心(メッシュの原点にするワールド座標)を指定して作る版。凸の塊の集まり(ConvexBodyBuilder)は体積の重心を中心にする
        public static Mesh BuildMesh(List<FractureVertex> surface, List<FractureVertex> caps, Vector3 center, Matrix4x4 worldToSolid) =>
            CreateMesh(BuildMeshArrays(surface, caps, center, worldToSolid));

        // Mesh にする前の配列(どのスレッドでも作れる。Mesh を作るのはメインスレッドだけ)
        // 組み立て(ConvexBodyBuilder)は専用のスレッドで動くので、そこでは配列まで作り、Mesh はメインスレッドで CreateMesh する
        public sealed class MeshArrays
        {
            public Vector3[] vertices;
            public Vector3[] normals;
            public Vector2[] uv;
            public Vector4[] solid;   // UV チャンネル3(立体テクスチャの座標と縁からの近さ)
            public int[] surface;     // サブメッシュ0 の三角形
            public int[] caps;        // サブメッシュ1 の三角形
        }

        // 配列を作る(スレッドに安全: Unity のオブジェクトに触らない)
        public static MeshArrays BuildMeshArrays(List<FractureVertex> surface, List<FractureVertex> caps, Vector3 center, Matrix4x4 worldToSolid)
        {
            int surfaceCount = surface.Count - surface.Count % 3;
            int capCount = caps.Count - caps.Count % 3;
            int count = surfaceCount + capCount;
            Vector3 c = center;

            var a = new MeshArrays
            {
                vertices = new Vector3[count],
                normals = new Vector3[count],
                uv = new Vector2[count],
                solid = new Vector4[count],
                surface = new int[surfaceCount],
                caps = new int[capCount],
            };

            void Write(int i, FractureVertex v)
            {
                Vector3 world = v.position;
                a.vertices[i] = world - c;
                a.normals[i] = v.normal;
                a.uv[i] = v.uv;
                Vector3 s = worldToSolid.MultiplyPoint3x4(world);
                a.solid[i] = new Vector4(s.x, s.y, s.z, v.edge);
            }
            for (int i = 0; i < surfaceCount; i++) { Write(i, surface[i]); a.surface[i] = i; }
            for (int i = 0; i < capCount; i++) { Write(surfaceCount + i, caps[i]); a.caps[i] = surfaceCount + i; }
            return a;
        }

        // 配列から Mesh を作る(メインスレッドのみ)
        public static Mesh CreateMesh(MeshArrays a)
        {
            var mesh = new Mesh();
            if (a.vertices.Length > 65535) mesh.indexFormat = UnityEngine.Rendering.IndexFormat.UInt32; // 頂点が多い時は32bitインデックスにする
            mesh.vertices = a.vertices;
            mesh.normals = a.normals;
            mesh.uv = a.uv;
            mesh.SetUVs(SolidUVChannel, a.solid);
            mesh.subMeshCount = 2;
            mesh.SetTriangles(a.surface, 0, false);
            mesh.SetTriangles(a.caps, 1, false);
            mesh.RecalculateBounds();
            return mesh;
        }

        // 当たり判定用の頂点(3頂点で1三角形)から Mesh を作る(メインスレッドのみ)
        public static Mesh CreateColliderMesh(Vector3[] vertices)
        {
            var indices = new int[vertices.Length];
            for (int i = 0; i < indices.Length; i++) indices[i] = i;
            var mesh = new Mesh();
            if (vertices.Length > 65535) mesh.indexFormat = UnityEngine.Rendering.IndexFormat.UInt32;
            mesh.vertices = vertices;
            mesh.triangles = indices;
            return mesh;
        }

        // ガラス・予備の塊のように、ジョブを通らずに作ったメッシュにも立体テクスチャ用の座標を書く(縁からの近さは 1 = 全部縁)
        // localToSolid: そのメッシュのローカル座標 → 元の物体の座標
        public static void WriteSolidCoords(Mesh mesh, Matrix4x4 localToSolid)
        {
            var vertices = mesh.vertices;
            var solid = new Vector4[vertices.Length];
            for (int i = 0; i < vertices.Length; i++)
            {
                Vector3 s = localToSolid.MultiplyPoint3x4(vertices[i]);
                solid[i] = new Vector4(s.x, s.y, s.z, 1f);
            }
            mesh.SetUVs(SolidUVChannel, solid);
        }

        // 当たり判定用に、見た目のメッシュを少しだけ内側に縮めたメッシュを作る
        // ぴったり噛み合った破片同士が、接触判定の余白の分だけ生成時に押し合って震えないようにするため
        // 各頂点を法線の逆向きに動かすだけで、凸包にした時に全体がほぼ均等に内側へ縮む
        // (visualMesh.triangles は全サブメッシュの三角形をまとめて返すので、表面と切り口の両方が入る)
        public static Mesh BuildInsetColliderMesh(Mesh visualMesh) => BuildInsetColliderMesh(visualMesh, Vector3.zero);

        // offset: 縮めた後に全頂点をずらす量(複合コライダーで、セルの当たり判定を塊の中心基準に置き直す時に使う)
        public static Mesh BuildInsetColliderMesh(Mesh visualMesh, Vector3 offset)
        {
            const float maxInset = 0.002f; // 2mm
            Vector3 size = visualMesh.bounds.size;
            float inset = Mathf.Min(maxInset, Mathf.Min(size.x, Mathf.Min(size.y, size.z)) * 0.1f); // 薄い破片が潰れないように上限を設ける

            var vertices = visualMesh.vertices;
            var normals = visualMesh.normals;
            for (int i = 0; i < vertices.Length; i++)
                vertices[i] += offset - normals[i] * inset;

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
