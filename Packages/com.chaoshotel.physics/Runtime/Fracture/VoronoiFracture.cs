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
        //
        // 木目に沿って細長く割る仕組み: 木目の方向だけ縮めた空間で二等分面を求めて、元の空間に戻す。
        // 縮めた空間で普通の形のセルは、元に戻すと木目方向に引き伸ばされて細長くなる。
        // 縮める変換Pは線形なので、境界面は平面のまま(ジョブ側は普通の平面として扱えばよい)
        public static void BuildCellPlanes(List<Vector3> seeds, int cellIndex, Bounds bounds, Vector3 grainAxis, float grainStretch, List<float4> planes)
        {
            planes.Clear();
            AddBoundsPlanes(planes, bounds);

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
        NativeArray<FractureVertex> triangles;
        readonly List<NativeArray<float4>> planeArrays = new List<NativeArray<float4>>();
        readonly List<NativeList<FractureVertex>> outputs = new List<NativeList<FractureVertex>>();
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

            for (int s = 0; s < seeds.Count; s++)
            {
                VoronoiFracture.BuildCellPlanes(seeds, s, bounds, grainAxis, grainStretch, planeList);

                var cellPlanes = new NativeArray<float4>(planeList.ToArray(), Allocator.Persistent);
                var output = new NativeList<FractureVertex>(256, Allocator.Persistent);
                planeArrays.Add(cellPlanes);
                outputs.Add(output);

                handles[s] = new FractureCellJob
                {
                    triangles = triangles,
                    cellPlanes = cellPlanes,
                    meshCenter = bounds.center,
                    meshExtent = bounds.size.magnitude + 1f,
                    outVertices = output,
                }.Schedule();
            }

            handle = JobHandle.CombineDependencies(handles);
            handles.Dispose();
            JobHandle.ScheduleBatchedJobs(); // すぐにワーカースレッドで走り始めさせる
        }

        // 計算の完了を待ってMeshを作る(Meshの作成はメインスレッドでしかできない)。小さすぎる破片は捨てる
        // 割合だけで判定すると、ホテルの壁のような大きい物の「小さい破片」が人より大きくなるので、絶対的な体積でも判定する
        public List<FracturePiece> Complete(float totalVolume, float minFragmentVolume)
        {
            handle.Complete();

            var pieces = new List<FracturePiece>();
            foreach (var output in outputs)
            {
                if (output.Length < 3) continue; // このセルに元メッシュが無かった(空洞部分など)

                Mesh mesh = FractureMeshUtility.BuildMesh(output, out Vector3 center);
                Vector3 b = mesh.bounds.size;
                float cellVolume = b.x * b.y * b.z;
                if (cellVolume < totalVolume * 0.0005f || cellVolume < minFragmentVolume)
                {
                    Object.Destroy(mesh); // 使わないメッシュはその場で破棄する(残すとメモリリークになる)
                    continue;
                }

                pieces.Add(new FracturePiece(mesh, center, cellVolume * 0.5f));
            }

            Dispose();
            return pieces;
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;

            handle.Complete(); // ジョブが使っている最中のメモリは解放できないので、先に完了を待つ
            if (triangles.IsCreated) triangles.Dispose();
            foreach (var planes in planeArrays) planes.Dispose();
            foreach (var output in outputs) output.Dispose();
            planeArrays.Clear();
            outputs.Clear();
        }
    }
}
